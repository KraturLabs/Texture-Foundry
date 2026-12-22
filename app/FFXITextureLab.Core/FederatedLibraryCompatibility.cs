using Microsoft.Data.Sqlite;

namespace FFXITextureLab.Core;

public sealed class EnhancementCompatibilitySession
{
    private readonly SavedVariantCompatibility _evidence;
    private readonly Dictionary<(string Source, string Requirements), VariantCompatibility> _answers;

    internal EnhancementCompatibilitySession(SavedVariantCompatibility evidence, string recipe,
        IReadOnlyDictionary<(string Source, string Requirements), VariantCompatibility>? answers = null)
    {
        _evidence = evidence;
        Recipe = recipe;
        _answers = answers is null ? new() : new(answers);
    }

    public string Recipe { get; }

    /// <summary>The model recipes snapshotted when this session began; the whole run uses them.</summary>
    public EnhanceRecipes ModelRecipes => _evidence.ModelRecipes;

    internal VariantCompatibility Resolve(string source,
        IReadOnlyCollection<RequiredVariantOccurrence> occurrences)
    {
        var key = (source, _evidence.RequirementsKey(occurrences));
        if (!_answers.TryGetValue(key, out var result))
        {
            result = _evidence.ResolveCompatibleVariant(source, Recipe, occurrences);
            _answers[key] = result;
        }
        return result;
    }

    internal VariantCompatibility Revalidate(string source,
        IReadOnlyCollection<RequiredVariantOccurrence> occurrences)
    {
        var result = _evidence.ResolveCompatibleVariant(source, Recipe, occurrences);
        _answers[(source, _evidence.RequirementsKey(occurrences))] = result;
        return result;
    }

    internal RepairableSavedVariant? ResolveRepairable(string source,
        IReadOnlyCollection<RequiredVariantOccurrence> occurrences) =>
        _evidence.ResolveRepairableVariant(source, Recipe, occurrences);

    internal void RefreshRegisteredSource(string source)
    {
        _evidence.RefreshSource(source);
        foreach (var key in _answers.Keys
                     .Where(key => key.Source.Equals(source, StringComparison.OrdinalIgnoreCase)).ToArray())
            _answers.Remove(key);
    }
}

public sealed partial class FederatedLibrary
{
    internal sealed record CompatibilityOccurrence(string NodeId, string Source, string RelativePath,
        string LocationId, string SourcePath, string PolicyMode);

    /// <summary>The Enhance model recipes every compatibility answer from this instance uses. The
    /// owner supplies the resolved configuration (Default unless told otherwise); Core never reads
    /// mutable settings for it, so saved local settings cannot change Library decisions implicitly.</summary>
    public EnhanceRecipes ModelRecipes { get; set; } = EnhanceRecipes.Default;

    public SavedVariantCompatibility CreateCompatibilityEvaluator() =>
        new(DatabasePath, ObjectRoot, modelRecipes: ModelRecipes);

    public EnhancementCompatibilitySession CreateEnhancementCompatibilitySession() =>
        new(CreateCompatibilityEvaluator(), ActiveRecipe);

    internal List<CompatibilityOccurrence> CompatibilityOccurrences(
        IReadOnlyCollection<string>? nodeIds = null, bool selectedOnly = false, string? sourceHash = null)
    {
        using var command = _connection.CreateCommand();
        var filter = selectedOnly ? "JOIN selections s ON s.node_id=m.node_id AND s.selected=1" : "";
        var cte = "";
        if (nodeIds is not null)
        {
            if (nodeIds.Count == 0) return [];
            var parameters = nodeIds.Select((id, index) =>
            {
                var name = "$node" + index;
                command.Parameters.AddWithValue(name, id);
                return name;
            });
            cte = "WITH RECURSIVE requested(id) AS (SELECT id FROM logical_nodes WHERE id IN (" +
                string.Join(',', parameters) + ") UNION SELECT n.id FROM logical_nodes n JOIN requested p ON n.parent_id=p.id) ";
            filter += " JOIN requested r ON r.id=m.node_id";
        }
        command.CommandText = cte + """
            SELECT DISTINCT m.node_id,d.sha256,d.relative_path,d.location_id,
                l.game_root,m.policy_mode
            FROM logical_location_path_membership m
            """ + " " + filter + " " + """
            JOIN installation_inventory d ON d.location_id=m.location_id AND d.relative_path=m.relative_path
                AND d.exists_on_disk=1 AND d.sha256 IS NOT NULL
            JOIN locations l ON l.id=d.location_id AND l.enabled=1 AND l.table_fingerprint IS NOT NULL
            """ + (sourceHash is null ? "" : " WHERE d.sha256=$source ") + " ORDER BY m.node_id,d.sha256,d.relative_path COLLATE NOCASE,d.location_id;";
        if (sourceHash is not null) command.Parameters.AddWithValue("$source", sourceHash);
        using var reader = command.ExecuteReader();
        var rows = new List<CompatibilityOccurrence>();
        var roots = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            var root = reader.GetString(4);
            if (!roots.TryGetValue(root, out var exists)) roots[root] = exists = Directory.Exists(root);
            // A game whose folder is gone (drive unplugged, moved) has nothing to enhance; another enabled game
            // with the same file still does.
            if (!exists) continue;
            rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
            reader.GetString(3), Path.Combine(root, reader.GetString(2).Replace('/', Path.DirectorySeparatorChar)), reader.GetString(5)));
        }
        return rows;
    }

    private static Dictionary<string, VariantCompatibility> ResolveOccurrences(
        SavedVariantCompatibility evaluator, string recipe, IEnumerable<CompatibilityOccurrence> occurrences,
        Dictionary<string, VariantCompatibility>? evaluationResults = null)
    {
        var result = new Dictionary<string, VariantCompatibility>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in occurrences.GroupBy(o => o.Source, StringComparer.OrdinalIgnoreCase))
        {
            var requirements = group.Select(o => new RequiredVariantOccurrence(o.RelativePath, o.PolicyMode))
                .Distinct().OrderBy(o => o.RelativePath, StringComparer.OrdinalIgnoreCase).ThenBy(o => o.PolicyMode).ToArray();
            var key = group.Key + "|" + string.Join("|", requirements.Select(o => o.RelativePath.ToUpperInvariant() + ":" + o.PolicyMode));
            if (evaluationResults is not null && evaluationResults.TryGetValue(key, out var existing)) result[group.Key] = existing;
            else
            {
                result[group.Key] = evaluator.ResolveCompatibleVariant(group.Key, recipe, requirements);
                if (evaluationResults is not null) evaluationResults[key] = result[group.Key];
            }
        }
        return result;
    }

    private static Dictionary<string, VariantCompatibility> ResolveOccurrences(
        EnhancementCompatibilitySession session, IEnumerable<CompatibilityOccurrence> occurrences)
    {
        var result = new Dictionary<string, VariantCompatibility>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in occurrences.GroupBy(o => o.Source, StringComparer.OrdinalIgnoreCase))
        {
            var requirements = group.Select(o => new RequiredVariantOccurrence(o.RelativePath, o.PolicyMode))
                .Distinct().OrderBy(o => o.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(o => o.PolicyMode).ToArray();
            result[group.Key] = session.Resolve(group.Key, requirements);
        }
        return result;
    }

    private static LogicalPathProgress PathCompatibility(IEnumerable<CompatibilityOccurrence> occurrences,
        IReadOnlyDictionary<string, VariantCompatibility> resolved)
    {
        var paths = occurrences.GroupBy(o => o.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray();
        return new(paths.Length, paths.Count(p => p.All(o => resolved[o.Source].IsCompatible)));
    }

    private LogicalPathProgress CompatiblePathProgress(IReadOnlyCollection<string> nodeIds)
    {
        var occurrences = CompatibilityOccurrences(nodeIds);
        if (occurrences.Count == 0) return new(0, 0);
        return PathCompatibility(occurrences, ResolveOccurrences(CreateCompatibilityEvaluator(), ActiveRecipe, occurrences));
    }

    internal LogicalPathProgress CompatiblePathProgress(IReadOnlyCollection<string> nodeIds,
        EnhancementCompatibilitySession session)
    {
        RequireSession(session);
        var occurrences = CompatibilityOccurrences(nodeIds);
        if (occurrences.Count == 0) return new(0, 0);
        return PathCompatibility(occurrences, ResolveOccurrences(session, occurrences));
    }

    private IReadOnlyDictionary<string, LogicalNodeProgress> CompatibleNodeProgress()
    {
        var occurrences = CompatibilityOccurrences();
        var evaluator = CreateCompatibilityEvaluator();
        var recipe = ActiveRecipe;
        var parents = new Dictionary<string, string?>(StringComparer.Ordinal);
        using (var command = _connection.CreateCommand())
        {
            command.CommandText = "SELECT id,parent_id FROM logical_nodes;";
            using var reader = command.ExecuteReader();
            while (reader.Read()) parents[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
        }
        var groups = new Dictionary<string, List<CompatibilityOccurrence>>(StringComparer.Ordinal);
        foreach (var occurrence in occurrences)
        {
            string? id = occurrence.NodeId;
            var seen = new HashSet<string>();
            while (id is not null && seen.Add(id))
            {
                if (!groups.TryGetValue(id, out var list)) groups[id] = list = [];
                list.Add(occurrence);
                id = parents.GetValueOrDefault(id);
            }
        }
        var result = new Dictionary<string, LogicalNodeProgress>(StringComparer.Ordinal);
        // Ancestors repeat the same requirements. Share answers only within this one rollup;
        // subsequent refreshes and execution always recheck retained-object stamps.
        var evaluationResults = new Dictionary<string, VariantCompatibility>(StringComparer.Ordinal);
        foreach (var (id, rows) in groups)
        {
            var progress = PathCompatibility(rows, ResolveOccurrences(evaluator, recipe, rows, evaluationResults));
            result[id] = new(id, progress.PathCount, progress.FinishedPathCount);
        }
        return result;
    }

    private EnhancementQueueSummary CompatibleSelectionPreview(EnhancementCompatibilitySession? session = null)
    {
        var recipe = ActiveRecipe;
        var occurrences = CompatibilityOccurrences(selectedOnly: true);
        var resolved = session is null
            ? ResolveOccurrences(CreateCompatibilityEvaluator(), recipe, occurrences)
            : ResolveOccurrences(RequireSession(session), occurrences);
        var reusable = resolved.Values.Count(r => r.IsCompatible);
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT source_dat_sha256,state FROM enhancement_queue WHERE recipe_id=$recipe;";
        command.Parameters.AddWithValue("$recipe", recipe);
        using var reader = command.ExecuteReader();
        var complete = 0;
        var failed = 0;
        while (reader.Read())
            if (resolved.TryGetValue(reader.GetString(0), out var result))
            {
                if (reader.GetString(1) == "complete") complete++;
                if (!result.IsCompatible && reader.GetString(1) == "failed") failed++;
            }
        return new(recipe, resolved.Count, reusable, resolved.Count - reusable, complete, failed,
            CompatibleActivationRequiredCount(resolved));
    }

    internal int CompatibleActivationRequiredCount(
        IReadOnlyDictionary<string, VariantCompatibility> resolved)
    {
        var targets = resolved.Values.Where(result => result.IsCompatible)
            .Select(result => result.Variant!)
            .ToDictionary(variant => variant.SourceDatSha256, StringComparer.OrdinalIgnoreCase);
        if (targets.Count == 0) return 0;

        using var command = _connection.CreateCommand();
        command.CommandText = """
            WITH selected_sources AS (
              SELECT DISTINCT d.sha256
              FROM logical_location_path_membership m
              JOIN selections s ON s.node_id=m.node_id AND s.selected=1
              JOIN installation_inventory d ON d.location_id=m.location_id AND d.relative_path=m.relative_path
                AND d.exists_on_disk=1 AND d.sha256 IS NOT NULL
              JOIN locations l ON l.id=d.location_id AND l.enabled=1 AND l.table_fingerprint IS NOT NULL
            )
            SELECT s.sha256,p.variant_key,b.recipe_id,b.policy_mode,b.variant_key
            FROM selected_sources s
            LEFT JOIN preferred_built_variants p ON p.source_dat_sha256=s.sha256
            LEFT JOIN active_built_recipes b ON b.source_dat_sha256=s.sha256;
            """;
        var current = new Dictionary<string, (string Preferred, string? Recipe, string? Policy, string? Active)>(
            StringComparer.OrdinalIgnoreCase);
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                current[reader.GetString(0)] = (
                    reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4));

        return targets.Count(pair =>
        {
            if (!current.TryGetValue(pair.Key, out var choice)) return true;
            var target = pair.Value;
            return !choice.Preferred.Equals(target.VariantKey, StringComparison.Ordinal) ||
                   !string.Equals(choice.Recipe, target.RecipeId, StringComparison.Ordinal) ||
                   !string.Equals(choice.Policy, target.PolicyMode, StringComparison.Ordinal) ||
                   !string.Equals(choice.Active, target.VariantKey, StringComparison.Ordinal);
        });
    }

    private EnhancementQueueSummary QueueCompatibleSelection(EnhancementCompatibilitySession? session = null)
    {
        var recipe = ActiveRecipe;
        if (!BuildVariants.IsKnown(recipe)) throw new InvalidOperationException("The selected treatment is unknown.");
        var occurrences = CompatibilityOccurrences(selectedOnly: true);
        var resolved = session is null
            ? ResolveOccurrences(CreateCompatibilityEvaluator(), recipe, occurrences)
            : ResolveOccurrences(RequireSession(session), occurrences);
        using var lease = AcquireSerializedWrite();
        using var transaction = BeginSerializedWrite();
        ExecuteInTransaction(transaction, "DELETE FROM enhancement_queue WHERE recipe_id=$recipe;", ("$recipe", recipe));
        foreach (var group in occurrences.GroupBy(o => o.Source, StringComparer.OrdinalIgnoreCase))
        {
            if (resolved[group.Key].IsCompatible) continue;
            var owner = group.OrderBy(o => o.LocationId, StringComparer.Ordinal).ThenBy(o => o.RelativePath, StringComparer.OrdinalIgnoreCase).First();
            var policy = group.Any(o => o.PolicyMode == EnhancementPolicies.Other) ? EnhancementPolicies.Other : EnhancementPolicies.Default;
            ExecuteInTransaction(transaction, """
                INSERT INTO enhancement_queue(source_dat_sha256,recipe_id,relative_path,location_id,source_path,
                    state,error,policy_mode,scan_policy_json,scan_policy_sha256,updated_at_utc)
                VALUES($source,$recipe,$path,$location,$sourcePath,'queued',NULL,$policy,NULL,NULL,$now);
                """, ("$source", group.Key), ("$recipe", recipe), ("$path", owner.RelativePath),
                ("$location", owner.LocationId), ("$sourcePath", owner.SourcePath), ("$policy", policy),
                ("$now", DateTimeOffset.UtcNow.ToString("O")));
        }
        transaction.Commit();
        var reusable = resolved.Values.Count(r => r.IsCompatible);
        return new(recipe, resolved.Count, reusable, resolved.Count - reusable, 0, 0,
            CompatibleActivationRequiredCount(resolved));
    }

    private bool CompatibleSelectionMatchesPending(EnhancementCompatibilitySession? session = null)
    {
        var recipe = ActiveRecipe;
        var occurrences = CompatibilityOccurrences(selectedOnly: true);
        var resolved = session is null
            ? ResolveOccurrences(CreateCompatibilityEvaluator(), recipe, occurrences)
            : ResolveOccurrences(RequireSession(session), occurrences);
        var remaining = occurrences.GroupBy(o => o.Source).Where(g => !resolved[g.Key].IsCompatible)
            .Select(g => (g.Key, g.Any(o => o.PolicyMode == EnhancementPolicies.Other) ? EnhancementPolicies.Other : EnhancementPolicies.Default)).ToHashSet();
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT source_dat_sha256,policy_mode FROM enhancement_queue WHERE recipe_id=$recipe AND state IN ('queued','failed');";
        command.Parameters.AddWithValue("$recipe", recipe);
        using var reader = command.ExecuteReader();
        var pending = new HashSet<(string, string)>();
        while (reader.Read()) pending.Add((reader.GetString(0), reader.GetString(1)));
        return pending.Count > 0 && remaining.SetEquals(pending);
    }
    /// <summary>Saved output of a queued DAT that needs only its transparency rewritten, or null.</summary>
    internal RepairableSavedVariant? RepairableQueuedVariant(EnhancementQueueItem item, EnhancementCompatibilitySession session)
    {
        RequireSession(session);
        var occurrences = CompatibilityOccurrences(sourceHash: item.SourceDatSha256)
            .Select(o => new RequiredVariantOccurrence(o.RelativePath, item.PolicyMode)).Distinct().ToArray();
        return occurrences.Length == 0 ? null : session.ResolveRepairable(item.SourceDatSha256, occurrences);
    }

    // Called only during the explicit enhancement action. Revalidate and choose a saved
    // output that became reusable after planning, then retire its queued work.
    internal bool TryReuseQueuedVariant(EnhancementQueueItem item, EnhancementCompatibilitySession session)
    {
        RequireSession(session);
        var occurrences = CompatibilityOccurrences(sourceHash: item.SourceDatSha256)
            .Select(o => new RequiredVariantOccurrence(o.RelativePath, item.PolicyMode)).Distinct().ToArray();
        if (occurrences.Length == 0) throw new InvalidDataException("The queued source is no longer in enabled inventory.");
        // Recheck the retained object/report stamps at the actual reuse boundary. This still
        // uses the run-scoped evidence universe; it does not reload every saved variant.
        var result = session.Revalidate(item.SourceDatSha256, occurrences);
        if (result.Status == "Conflicting occurrence-specific treatment requirements")
            throw new InvalidDataException(result.Status);
        if (!result.IsCompatible) return false;
        if (!File.Exists(item.SourcePath) || FileHash.Sha256(item.SourcePath) != item.SourceDatSha256)
            throw new InvalidDataException("The queued source DAT is missing or changed.");
        using var lease = AcquireSerializedWrite();
        using var transaction = BeginSerializedWrite();
        var variant = result.Variant!;
        ExecuteInTransaction(transaction, """
            INSERT OR REPLACE INTO active_built_recipes(source_dat_sha256,recipe_id,policy_mode,variant_key)
                VALUES($source,$recipe,$policy,$key);
            INSERT OR REPLACE INTO preferred_built_variants(source_dat_sha256,variant_key) VALUES($source,$key);
            DELETE FROM enhancement_queue WHERE source_dat_sha256=$source AND recipe_id=$recipe;
            """, ("$source", item.SourceDatSha256), ("$recipe", item.RecipeId),
            ("$policy", variant.PolicyMode), ("$key", variant.VariantKey));
        transaction.Commit();
        return true;
    }

    /// <summary>Explicit output-choice operation. Call only from the user's Use/Enhance action;
    /// actual installation still uses the existing guarded pack synchronization.</summary>
    public int UseCompatibleSelectedVariants(CancellationToken cancellationToken = default) =>
        UseCompatibleSelectedVariants(CreateEnhancementCompatibilitySession(), cancellationToken);

    public int UseCompatibleSelectedVariants(EnhancementCompatibilitySession session,
        CancellationToken cancellationToken = default)
    {
        var recipe = ActiveRecipe;
        RequireSession(session);
        var occurrences = CompatibilityOccurrences(selectedOnly: true);
        var resolved = ResolveOccurrences(session, occurrences);
        cancellationToken.ThrowIfCancellationRequested();
        var qualifying = occurrences.Where(o => resolved[o.Source].IsCompatible).ToArray();
        foreach (var occurrence in qualifying.DistinctBy(o => (o.LocationId, o.RelativePath)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Persisted inventory stamps are the normal source trust model. A changed stamp
            // must prove its exact bytes again before a saved variant becomes the chosen output.
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT byte_count,mtime_utc_ticks FROM installation_inventory WHERE location_id=$location AND relative_path=$path AND sha256=$source AND exists_on_disk=1;";
            command.Parameters.AddWithValue("$location", occurrence.LocationId);
            command.Parameters.AddWithValue("$path", occurrence.RelativePath);
            command.Parameters.AddWithValue("$source", occurrence.Source);
            using var reader = command.ExecuteReader();
            var info = new FileInfo(occurrence.SourcePath);
            if (!reader.Read() || !info.Exists) throw new InvalidDataException("A selected source is no longer available.");
            if ((reader.IsDBNull(0) || reader.IsDBNull(1) || reader.GetInt64(0) != info.Length || reader.GetInt64(1) != info.LastWriteTimeUtc.Ticks) &&
                FileHash.Sha256(occurrence.SourcePath) != occurrence.Source)
                throw new InvalidDataException("A selected source changed; check installations before using saved output.");
        }
        // Source validation can take time. Recheck retained-object stamps again at actual use.
        foreach (var group in qualifying.GroupBy(o => o.Source))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = session.Revalidate(group.Key,
                group.Select(o => new RequiredVariantOccurrence(o.RelativePath, o.PolicyMode)).ToArray());
            if (!current.IsCompatible) throw new InvalidDataException("A saved variant changed before use. Refresh and try again.");
            resolved[group.Key] = current;
        }
        if (ActiveRecipe != recipe) throw new InvalidDataException("The selected treatment changed before use.");
        using var lease = AcquireSerializedWrite(cancellationToken);
        using var transaction = BeginSerializedWrite(cancellationToken);
        foreach (var result in resolved.Values.Where(r => r.IsCompatible))
        {
            var variant = result.Variant!;
            ExecuteInTransaction(transaction, """
                INSERT OR REPLACE INTO active_built_recipes(source_dat_sha256,recipe_id,policy_mode,variant_key)
                    VALUES($source,$recipe,$policy,$key);
                INSERT OR REPLACE INTO preferred_built_variants(source_dat_sha256,variant_key) VALUES($source,$key);
                """, ("$source", variant.SourceDatSha256), ("$recipe", variant.RecipeId),
                ("$policy", variant.PolicyMode), ("$key", variant.VariantKey));
        }
        transaction.Commit();
        return resolved.Values.Count(r => r.IsCompatible);
    }

    private EnhancementCompatibilitySession RequireSession(EnhancementCompatibilitySession session)
    {
        if (!session.Recipe.Equals(ActiveRecipe, StringComparison.Ordinal))
            throw new InvalidDataException(
                "The selected treatment changed after enhancement compatibility was prepared.");
        return session;
    }

}
