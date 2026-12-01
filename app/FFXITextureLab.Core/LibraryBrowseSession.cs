using Microsoft.Data.Sqlite;
using Occurrence = FFXITextureLab.Core.FederatedLibrary.CompatibilityOccurrence;

namespace FFXITextureLab.Core;

// Window/session-owned read results, not execution authority. Prepare is called on a worker;
// selection projects the ready results without reading availability or resolving compatibility.
public sealed class LibraryBrowseSession
{
    private readonly object _gate = new();
    private SavedVariantCompatibility? _evidence;
    private BrowseAvailability? _availability;
    private readonly Dictionary<(string Recipe, string Source, string Requirements), VariantCompatibility> _answers = new();
    private readonly Dictionary<string, LibraryBrowseView> _views = new(StringComparer.Ordinal);

    public LibraryBrowseView Prepare(FederatedLibrary library, string recipe,
        bool refreshAvailability = false, bool refreshEvidence = false)
    {
        lock (_gate)
        {
            if (refreshEvidence)
            {
                _evidence = null;
                _answers.Clear();
                _views.Clear();
            }
            if (refreshAvailability) { _availability = null; _views.Clear(); }
            _availability ??= library.CaptureBrowseAvailability();
            if (_views.TryGetValue(recipe, out var ready)) return ready;
            _evidence ??= library.CreateCompatibilityEvaluator();
            var answers = new Dictionary<(string Source, string Requirements), VariantCompatibility>();
            foreach (var source in _availability.Occurrences.GroupBy(o => o.Source))
            {
                var requirements = source.Select(o => new RequiredVariantOccurrence(o.RelativePath, o.PolicyMode)).Distinct().ToArray();
                // Every selected subset is either one signature/policy or conflicting. Prepare
                // those equivalent requests once, using the resolver's own requirement identity.
                var requests = requirements.Select(o => (IReadOnlyCollection<RequiredVariantOccurrence>)new[] { o })
                    .Append(requirements).DistinctBy(r => _evidence.RequirementsKey(r));
                foreach (var request in requests)
                {
                    var key = _evidence.RequirementsKey(request);
                    if (!_answers.TryGetValue((recipe, source.Key, key), out var result))
                    {
                        result = _evidence.ResolveCompatibleVariant(source.Key, recipe, request);
                        _answers[(recipe, source.Key, key)] = result;
                    }
                    answers[(source.Key, key)] = result;
                }
            }
            ready = new LibraryBrowseView(_availability, _evidence, recipe, answers);
            _views[recipe] = ready;
            return ready;
        }
    }
}

internal sealed record BrowseNode(string Id, string? Parent, string Kind, string Label, string SortKey);
internal sealed class BrowseAvailability(BrowseNode[] nodes, Occurrence[] occurrences)
{
    public BrowseNode[] Nodes { get; } = nodes;
    public Occurrence[] Occurrences { get; } = occurrences;
    public Dictionary<string, BrowseNode> ById { get; } = nodes.ToDictionary(n => n.Id);
    public Dictionary<string, Occurrence[]> Groups { get; } = Rollup(nodes, occurrences);

    private static Dictionary<string, Occurrence[]> Rollup(BrowseNode[] nodes, Occurrence[] occurrences)
    {
        var parents = nodes.ToDictionary(n => n.Id, n => n.Parent);
        var groups = new Dictionary<string, List<Occurrence>>();
        foreach (var occurrence in occurrences)
        {
            string? id = occurrence.NodeId;
            while (id is not null)
            {
                if (!groups.TryGetValue(id, out var list)) groups[id] = list = [];
                list.Add(occurrence);
                id = parents.GetValueOrDefault(id);
            }
        }
        return groups.ToDictionary(p => p.Key, p => p.Value.ToArray());
    }
}

public sealed class LibraryBrowseView
{
    private readonly BrowseAvailability _availability;
    private readonly SavedVariantCompatibility _evidence;
    private readonly IReadOnlyDictionary<(string Source, string Requirements), VariantCompatibility> _answers;
    private readonly Dictionary<string, int> _directWeights;
    private readonly Dictionary<string, int> _totalWeights;
    public string Recipe { get; }
    public IReadOnlyDictionary<string, LogicalNodeProgress> LogicalProgress { get; }
    public LogicalPathProgress LibraryProgress { get; }

    public EnhancementCompatibilitySession CreateEnhancementCompatibilitySession() =>
        new(_evidence, Recipe, _answers);

    internal LibraryBrowseView(BrowseAvailability availability, SavedVariantCompatibility evidence, string recipe,
        IReadOnlyDictionary<(string Source, string Requirements), VariantCompatibility> answers)
    {
        _availability = availability; _evidence = evidence; _answers = answers; Recipe = recipe;
        _directWeights = availability.Occurrences.GroupBy(o => o.NodeId)
            .ToDictionary(g => g.Key, g => g.Select(o => o.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        _totalWeights = availability.Groups.ToDictionary(p => p.Key,
            p => p.Value.Select(o => (o.NodeId, o.RelativePath.ToUpperInvariant())).Distinct().Count());
        LogicalProgress = availability.Groups.ToDictionary(p => p.Key, p =>
        {
            var progress = Progress(p.Value);
            return new LogicalNodeProgress(p.Key, progress.PathCount, progress.FinishedPathCount);
        });
        var supported = availability.Nodes.Where(n => n.Parent is null && n.Id != "family:other")
            .Select(n => n.Id);
        LibraryProgress = Progress(supported.SelectMany(id => availability.Groups.GetValueOrDefault(id) ?? []).ToArray());
    }

    private VariantCompatibility Compatibility(IGrouping<string, Occurrence> source) => _answers[(source.Key,
        _evidence.RequirementsKey(source.Select(o => new RequiredVariantOccurrence(o.RelativePath, o.PolicyMode)).Distinct().ToArray()))];

    private bool Compatible(IGrouping<string, Occurrence> source) => Compatibility(source).IsCompatible;

    private LogicalPathProgress Progress(Occurrence[] rows)
    {
        var compatibility = rows.GroupBy(o => o.Source).ToDictionary(g => g.Key, Compatibility);
        var resolved = compatibility.ToDictionary(pair => pair.Key, pair => pair.Value.IsCompatible);
        var paths = rows.GroupBy(o => o.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray();
        return new(paths.Length, paths.Count(p => p.All(o => resolved[o.Source])));
    }

    public int PathCount(IReadOnlyCollection<string> nodeIds) => nodeIds
        .SelectMany(id => _availability.Groups.GetValueOrDefault(id) ?? [])
        .Select(o => o.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    public LibraryBrowseSelection Selection(FederatedLibrary library)
    {
        var (intent, queue) = library.ReadBrowseSelection(Recipe);
        var selected = intent.Where(p => p.Value && _availability.ById.ContainsKey(p.Key)).Select(p => p.Key).ToHashSet();
        var weights = new Dictionary<string, int>();
        foreach (var node in selected)
        {
            var count = _directWeights.GetValueOrDefault(node);
            string? id = node;
            while (id is not null)
            {
                weights[id] = weights.GetValueOrDefault(id) + count;
                id = _availability.ById.GetValueOrDefault(id)?.Parent;
            }
        }
        var nodes = _availability.Nodes.Select(n =>
        {
            var count = weights.GetValueOrDefault(n.Id);
            var total = _totalWeights.GetValueOrDefault(n.Id);
            bool? state = count == 0 ? false : count == total ? true : null;
            return new LogicalNodeSummary(n.Id, n.Parent, n.Kind, n.Label,
                LogicalProgress.GetValueOrDefault(n.Id)?.PathCount ?? 0, state);
        }).ToArray();
        var rows = _availability.Occurrences.Where(o => selected.Contains(o.NodeId)).ToArray();
        var compatibility = rows.GroupBy(o => o.Source).ToDictionary(g => g.Key, Compatibility);
        var resolved = compatibility.ToDictionary(pair => pair.Key, pair => pair.Value.IsCompatible);
        var labels = _availability.Nodes.Where(n => selected.Contains(n.Id) && n.Kind != "family" &&
            !(n.Parent is not null && selected.Contains(n.Parent) && _availability.ById[n.Parent].Kind != "family"))
            .Take(12).Select(n => n.Label).ToArray();
        var summary = new LogicalSelectionSummary(selected.Count,
            rows.Select(o => o.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count(), labels, Recipe);
        var reusable = resolved.Values.Count(v => v);
        var preview = new EnhancementQueueSummary(Recipe, resolved.Count, reusable, resolved.Count - reusable,
            queue.Count(q => q.State == "complete" && resolved.ContainsKey(q.Source)),
            queue.Count(q => q.State == "failed" && resolved.TryGetValue(q.Source, out var compatible) && !compatible),
            library.CompatibleActivationRequiredCount(compatibility));
        return new(this, nodes, summary, preview);
    }
}

public sealed record LibraryBrowseSelection(LibraryBrowseView View, IReadOnlyList<LogicalNodeSummary> AllNodes,
    LogicalSelectionSummary Summary, EnhancementQueueSummary Preview)
{
    public IReadOnlyList<LogicalNodeSummary> Nodes(string? parent = null) => AllNodes.Where(n => n.ParentId == parent).ToArray();
    public IReadOnlyList<LogicalNodeSummary> Descendants(string parent)
    {
        var included = new HashSet<string> { parent };
        bool added;
        do { added = false; foreach (var n in AllNodes) if (n.ParentId is not null && included.Contains(n.ParentId)) added |= included.Add(n.Id); } while (added);
        return AllNodes.Where(n => n.Id != parent && included.Contains(n.Id)).ToArray();
    }
}

public sealed partial class FederatedLibrary
{
    internal BrowseAvailability CaptureBrowseAvailability()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT id,parent_id,kind,label,sort_key FROM logical_nodes ORDER BY sort_key COLLATE NOCASE;";
        var nodes = new List<BrowseNode>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) nodes.Add(new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        var occurrences = CompatibilityOccurrences().DistinctBy(o => (o.NodeId, o.Source, o.RelativePath.ToUpperInvariant(), o.PolicyMode)).ToArray();
        return new(nodes.ToArray(), occurrences);
    }

    internal (Dictionary<string, bool> Intent, List<(string Source, string State)> Queue) ReadBrowseSelection(string recipe)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT node_id,selected FROM selections;";
        var intent = new Dictionary<string, bool>();
        using (var reader = command.ExecuteReader()) while (reader.Read()) intent[reader.GetString(0)] = reader.GetBoolean(1);
        command.CommandText = "SELECT source_dat_sha256,state FROM enhancement_queue WHERE recipe_id=$recipe;";
        command.Parameters.AddWithValue("$recipe", recipe);
        var queue = new List<(string, string)>();
        using (var reader = command.ExecuteReader()) while (reader.Read()) queue.Add((reader.GetString(0), reader.GetString(1)));
        return (intent, queue);
    }
}
