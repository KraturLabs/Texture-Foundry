using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FFXITextureLab.Core;

public sealed record RequiredVariantOccurrence(string RelativePath, string PolicyMode);
public sealed record CompatibleSavedVariant(string VariantKey, string SourceDatSha256,
    string RecipeId, string PolicyMode, string ObjectSha256);
/// <summary>Saved output that lacks only the transparency fix (GitHub #13), with the files a repair reads.</summary>
public sealed record RepairableSavedVariant(string ObjectSha256, string ObjectPath, string ReportSha256, string ReportPath);
public sealed record VariantCompatibility(CompatibleSavedVariant? Variant, string Status)
{
    public bool IsCompatible => Variant is not null;
}

/// <summary>One read-only authority for retained output eligibility. Active/preferred pointers
/// are deliberately absent. Each evaluation snapshots persisted provenance; object/report trust
/// is reused only while its file stamp is unchanged, matching the existing object trust model.</summary>
public sealed class SavedVariantCompatibility
{
    private static readonly JsonSerializerOptions EvidenceJson = new() { PropertyNameCaseInsensitive = true };
    private sealed record Candidate(string Key, string Source, string Object, int Schema, string Json);
    private sealed record CachedObject(long Bytes, long Mtime, bool Valid);
    private static readonly ConcurrentDictionary<string, CachedObject> Objects = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Candidate>> _candidates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Bytes, long Mtime)> _verified = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _databasePath;
    private readonly string _objectRoot;
    private readonly string? _policyHash;
    /// <summary>The Enhance model recipes this evaluator answers for, supplied explicitly by the
    /// caller (the run/query snapshot). Saved output made with different recipes is not reusable;
    /// output saved before recipes existed is Default.</summary>
    public EnhanceRecipes ModelRecipes { get; }
    public int ObjectsHashed { get; private set; }
    public int ReportsParsed => 0; // Compatibility reads durable facts, never retained report contents.

    public SavedVariantCompatibility(string databasePath, string objectRoot, string? projectRoot = null,
        EnhanceRecipes? modelRecipes = null)
    {
        ModelRecipes = modelRecipes ?? EnhanceRecipes.Default;
        _databasePath = databasePath;
        _objectRoot = Path.GetFullPath(objectRoot);
        var root = projectRoot ?? ProjectLocator.FindProjectRoot();
        var policyPath = Path.Combine(root, "config", "texture_policy_profiles.json");
        // Match Python PolicySet.sha256: the SHA-256 of the raw policy-file bytes.
        // The selection policy is incorporated exactly once at the comparison below.
        _policyHash = File.Exists(policyPath) ? FileHash.Sha256(policyPath) : null;
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT variant_key,source_dat_sha256,object_sha256,validation_schema,provenance_json FROM built_dat_variants ORDER BY variant_key;";
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                var candidate = new Candidate(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4));
                if (!_candidates.TryGetValue(candidate.Source, out var list)) _candidates[candidate.Source] = list = [];
                list.Add(candidate);
            }
        command.CommandText = "SELECT object_sha256,byte_count,mtime_utc_ticks FROM verified_objects;";
        using var stamps = command.ExecuteReader();
        while (stamps.Read()) _verified[stamps.GetString(0)] = (stamps.GetInt64(1), stamps.GetInt64(2));
    }

    internal void RefreshSource(string source)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = _databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT variant_key,source_dat_sha256,object_sha256,validation_schema,provenance_json FROM built_dat_variants WHERE source_dat_sha256=$source ORDER BY variant_key;";
        command.Parameters.AddWithValue("$source", source);
        var candidates = new List<Candidate>();
        var objectHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var candidate = new Candidate(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4));
                candidates.Add(candidate);
                objectHashes.Add(candidate.Object);
                try
                {
                    using var provenance = JsonDocument.Parse(candidate.Json);
                    if (Text(provenance.RootElement, "reportSha256") is { } reportSha)
                        objectHashes.Add(reportSha);
                }
                catch (JsonException)
                {
                    // The resolver rejects malformed provenance without hiding other variants.
                }
            }
        }
        if (candidates.Count == 0) _candidates.Remove(source);
        else _candidates[source] = candidates;

        foreach (var hash in objectHashes) _verified.Remove(hash);
        if (objectHashes.Count == 0) return;
        command.Parameters.Clear();
        var parameters = objectHashes.Select((hash, index) =>
        {
            var name = "$object" + index;
            command.Parameters.AddWithValue(name, hash);
            return name;
        }).ToArray();
        command.CommandText = "SELECT object_sha256,byte_count,mtime_utc_ticks FROM verified_objects WHERE object_sha256 IN (" +
                              string.Join(',', parameters) + ");";
        using var stamps = command.ExecuteReader();
        while (stamps.Read()) _verified[stamps.GetString(0)] = (stamps.GetInt64(1), stamps.GetInt64(2));
    }

    public VariantCompatibility ResolveCompatibleVariant(string source, string recipe,
        IReadOnlyCollection<RequiredVariantOccurrence> occurrences) =>
        Resolve(source, recipe, occurrences, BuildReport.CurrentAlphaRecipe, out _);

    /// <summary>Output saved before the transparency fix that passes every other check, or null. Its colours are
    /// what Enhance would make again, so only its transparency needs rewriting.</summary>
    public RepairableSavedVariant? ResolveRepairableVariant(string source, string recipe,
        IReadOnlyCollection<RequiredVariantOccurrence> occurrences) =>
        Resolve(source, recipe, occurrences, alphaRecipe: null, out var reportSha).Variant is { } variant && reportSha is not null
            ? new(variant.ObjectSha256, Path.Combine(_objectRoot, variant.ObjectSha256[..2], variant.ObjectSha256),
                reportSha, Path.Combine(_objectRoot, reportSha[..2], reportSha))
            : null;

    private VariantCompatibility Resolve(string source, string recipe,
        IReadOnlyCollection<RequiredVariantOccurrence> occurrences, string? alphaRecipe, out string? variantReportSha)
    {
        variantReportSha = null;
        if (!BuildVariants.IsKnown(recipe) || occurrences.Count == 0 ||
            occurrences.Any(o => !EnhancementPolicies.IsKnown(o.PolicyMode)))
            return new(null, "Unknown source requirements");
        if (!_candidates.TryGetValue(source, out var candidates)) return new(null, "No saved variant");
        if (_policyHash is null)
            throw new InvalidOperationException("Saved-output compatibility cannot be checked: current policy definitions are unavailable.");
        var requestedPolicy = occurrences.Any(o => o.PolicyMode == EnhancementPolicies.Other)
            ? EnhancementPolicies.Other : EnhancementPolicies.Default;
        var failure = "Saved, but not currently provably compatible";
        foreach (var candidate in candidates)
        {
            try
            {
                using var document = JsonDocument.Parse(candidate.Json);
                var provenance = document.RootElement;
                if (Text(provenance, "recipeId") != recipe) continue;
                if (Text(provenance, "restorationRecipe") != ProcessReport.RefinedFourXRecipe)
                {
                    failure = "Saved variant predates the routed restoration recipe";
                    continue;
                }
                if (Text(provenance, "alphaRecipe") != alphaRecipe)
                {
                    failure = "Saved variant predates the transparency fix";
                    continue;
                }
                if ((Text(provenance, "modelRecipeId") ?? EnhanceRecipes.DefaultIdentity) != ModelRecipes.Identity)
                {
                    failure = "Saved variant used different model recipes";
                    continue;
                }
                var origin = Text(provenance, "source");
                // Before the opt-in policy existed, these two writers only built default content.
                var policy = Text(provenance, "policyMode") ??
                    (origin is "cumulative-enhance" or "legacy-project" ? EnhancementPolicies.Default : null);
                if (!EnhancementPolicies.IsKnown(policy) || !EnhancementPolicies.Satisfies(policy!, requestedPolicy)) continue;
                if (Text(provenance, "policyProfileSha256") is { } profile &&
                    (_policyHash is null || profile != FileHashText(_policyHash + "\nselection-policy=" + policy))) continue;
                if (candidate.Schema != 1 || Text(provenance, "sourceDatSha256") != source ||
                    Text(provenance, "outputSha256") != candidate.Object ||
                    FileHashText(candidate.Json) != candidate.Key) continue;
                var reportSha = Text(provenance, "reportSha256");
                if (!provenance.TryGetProperty("compatibilityEvidence", out var evidenceJson) ||
                    evidenceJson.ValueKind != JsonValueKind.Object)
                {
                    failure = "Saved variant lacks versioned compatibility evidence";
                    continue;
                }
                var evidence = evidenceJson.Deserialize<VariantCompatibilityEvidence>(EvidenceJson);
                if (evidence is null || evidence.Version != 1 || evidence.ReportSha256 != reportSha ||
                    evidence.PolicyMode != policy || evidence.PolicyProfileSha256 != Text(provenance, "policyProfileSha256"))
                    continue;
                var report = evidence.Facts;
                if (report is null || report.Validation is null || string.IsNullOrWhiteSpace(report.SourceRelativePath) || report.Status != "completed" || !report.ValidationPassed ||
                    report.Variant != recipe || report.Scale != BuildVariants.RequestedScale(recipe) ||
                    report.SourceSha256 != source || report.SourceSha256AfterBuild != source || !report.SourceHashMatches ||
                    report.OutputSha256 != candidate.Object ||
                    !report.Validation.UntouchedBlocksByteExact || !report.Validation.GateZeroBPassed ||
                    !report.Validation.AlphaExactAfterQuantization || !report.Validation.AllReplacementsSingleMip) continue;
                if (ReadObject(reportSha) is null) continue;
                var output = ReadObject(candidate.Object);
                if (output is null || output.Bytes != report.OutputBytes) continue;
                variantReportSha = reportSha;
                return new(new(candidate.Key, source, recipe, policy!, candidate.Object), "Compatible");
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
            { /* Incomplete or unreadable evidence is not compatibility. */ }
        }
        return new(null, failure);
    }

    // A browsing result may be shared only when every input that affects eligibility is equivalent.
    internal string RequirementsKey(IReadOnlyCollection<RequiredVariantOccurrence> occurrences)
    {
        if (occurrences.Count == 0 || occurrences.Any(o => !EnhancementPolicies.IsKnown(o.PolicyMode)))
            return "unknown";
        return occurrences.Any(o => o.PolicyMode == EnhancementPolicies.Other)
            ? EnhancementPolicies.Other : EnhancementPolicies.Default;
    }

    internal static void ForgetVerificationMemory(string objectRoot)
    {
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(objectRoot)) + Path.DirectorySeparatorChar;
        foreach (var key in Objects.Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            Objects.TryRemove(key, out _);
    }

    private CachedObject? ReadObject(string? sha)
    {
        if (sha is null || sha.Length != 64 || sha.Any(c => !Uri.IsHexDigit(c))) return null;
        var path = Path.Combine(_objectRoot, sha[..2], sha);
        var info = new FileInfo(path);
        if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
        var bytes = info.Length;
        var mtime = info.LastWriteTimeUtc.Ticks;
        if (Objects.TryGetValue(path, out var cached) && cached.Bytes == bytes && cached.Mtime == mtime) return cached.Valid ? cached : null;
        var trusted = _verified.TryGetValue(sha, out var stamp) && stamp.Bytes == bytes && stamp.Mtime == mtime;
        if (!trusted)
        {
            ObjectsHashed++;
            trusted = FileHash.Sha256(path).Equals(sha, StringComparison.OrdinalIgnoreCase);
        }
        info.Refresh();
        if (!info.Exists || info.Length != bytes || info.LastWriteTimeUtc.Ticks != mtime) return null;
        var result = new CachedObject(bytes, mtime, trusted);
        Objects[path] = result;
        return trusted ? result : null;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string FileHashText(string value) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
