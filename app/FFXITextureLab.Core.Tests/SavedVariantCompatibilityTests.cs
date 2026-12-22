using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using FFXITextureLab.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class SavedVariantCompatibilityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "compatibility-" + Guid.NewGuid().ToString("N"));
    private readonly FederatedLibrary _library;
    private readonly SqliteConnection _db;
    private int _entry;
    private readonly Dictionary<string, string> _sourceContents = new();

    public SavedVariantCompatibilityTests()
    {
        _library = new FederatedLibrary(_root);
        _db = new SqliteConnection($"Data Source={_library.DatabasePath};Pooling=False");
        _db.Open();
        Sql("INSERT INTO locations(id,display_name,game_root,enabled,table_fingerprint,updated_at_utc) VALUES('game','Game',$root,1,'known','now');", ("$root", _root));
        Sql("INSERT INTO logical_nodes(id,parent_id,kind,label,sort_key) VALUES('root',NULL,'family','Supported','0');");
    }

    [Fact]
    public async Task ScopedHistoricalVariantsAgreeAcrossProgressRowsAndEnhanceWithoutPointerWrites()
    {
        var a = BuildVariants.Enhanced4X;
        var b = BuildVariants.Enhanced2X;
        var onlyA = Source("only-a", "ROM/900/1.DAT");
        await Save(onlyA, "ROM/900/1.DAT", a, active: true);
        var historical = Source("historical", "ROM/900/2.DAT");
        AddOccurrence("shared", "ROM/900/3.DAT", historical);
        await Save(historical, "ROM/900/2.DAT", a, active: true);
        var historicalKey = await Save(historical, "ROM/900/2.DAT", b);
        var face = Source("face", "ROM/27/87.DAT");
        await Save(face, "ROM/27/87.DAT", b);
        var other = Source("other", "ROM/900/4.DAT", "other");
        await Save(other, "ROM/900/4.DAT", b);
        var changed = Source("changed", "ROM/900/5.DAT");
        await Save(Hash("old source"), "ROM/900/5.DAT", b);
        var missing = Source("missing", "ROM/900/6.DAT");
        await Save(missing, "ROM/900/6.DAT", b, damage: "missing");
        var corrupt = Source("corrupt", "ROM/900/7.DAT");
        await Save(corrupt, "ROM/900/7.DAT", b, damage: "corrupt");
        var multiple = Source("multiple", "ROM/900/8.DAT");
        var first = await Save(multiple, "ROM/900/8.DAT", b);
        var second = await Save(multiple, "ROM/900/8.DAT", b);
        await Save(multiple, "ROM/900/8.DAT", b, active: true, damage: "corrupt");
        var alpha = Source("alpha", "ROM/1/1.DAT");
        await Save(alpha, "ROM/1/1.DAT", b);
        Source("unavailable", "ROM/900/9.DAT", exists: false);
        var before = Snapshot();
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM logical_path_membership"));
        var session = new LibraryBrowseSession();
        foreach (var recipe in new[] { b, a, BuildVariants.Standard2X, b })
        {
            _library.ActiveRecipe = recipe;
            var expectedPaths = recipe == b ? 5 : recipe == a ? 3 : 0;
            var expectedSources = recipe == b ? 4 : recipe == a ? 2 : 0;
            var aggregate = _library.LogicalPathLibraryProgressForNodes(["root"]);
            Assert.Equal(new LogicalPathProgress(10, expectedPaths), aggregate);
            Assert.Equal(aggregate, _library.LogicalPathProgressForNodes(["root"]));
            var rows = _library.LogicalNodeProgressById();
            Assert.Equal(expectedPaths, rows["root"].FinishedPathCount);
            Assert.Equal(10, rows["root"].PathCount);
            Assert.Equal(recipe == b, rows["face"].IsFinished);
            Assert.False(rows.ContainsKey("unavailable"));
            var preview = _library.EnhancementQueuePreview();
            Assert.Equal(9, preview.SelectedSourceCount);
            Assert.Equal(expectedSources, preview.ReusableSourceCount);
            Assert.Equal(9 - expectedSources, preview.QueuedSourceCount);
            Assert.Equal(preview.SelectedSourceCount, preview.ReusableSourceCount + preview.QueuedSourceCount);
            var view = session.Prepare(_library, recipe);
            Assert.Same(view, session.Prepare(_library, recipe));
            Assert.Equal(aggregate, view.LibraryProgress);
            Assert.Equal(rows.OrderBy(p => p.Key), view.LogicalProgress.OrderBy(p => p.Key));
            Assert.Equal(preview, view.Selection(_library).Preview);
            Assert.Equal(_library.SelectionSummary().SelectedPathCount, view.Selection(_library).Summary.SelectedPathCount);
            Assert.Equal(_library.LogicalNodes(), view.Selection(_library).Nodes());
            Assert.Equal(before, Snapshot());
        }
        var evaluator = _library.CreateCompatibilityEvaluator();
        Assert.Equal(historicalKey, evaluator.ResolveCompatibleVariant(historical, b,
            [new("ROM/900/2.DAT", "default"), new("ROM/900/3.DAT", "default")]).Variant!.VariantKey);
        Assert.Equal(new[] { first, second }.Order(StringComparer.Ordinal).First(),
            evaluator.ResolveCompatibleVariant(multiple, b, [new("ROM/900/8.DAT", "default")]).Variant!.VariantKey);
        Assert.False(evaluator.ResolveCompatibleVariant(other, b, [new("ROM/900/4.DAT", "other")]).IsCompatible);
        Assert.False(evaluator.ResolveCompatibleVariant(changed, b, [new("ROM/900/5.DAT", "default")]).IsCompatible);
        Assert.Equal(0, evaluator.ObjectsHashed);
        Assert.Equal(0, evaluator.ReportsParsed);
        Assert.Equal(5, _library.QueueSelectedEnhancements().QueuedSourceCount);
        Assert.DoesNotContain(_library.NextEnhancementBatch(), item => item.SourceDatSha256 == historical || item.SourceDatSha256 == multiple);
    }

    [Fact]
    public async Task SavedEvidenceQualifiesButStampChangesFailClosed()
    {
        var source = Source("face", "ROM/27/87.DAT");
        var key = await Save(source, "ROM/27/87.DAT", BuildVariants.Enhanced2X);
        var evaluator = _library.CreateCompatibilityEvaluator();
        Assert.Equal(key, evaluator.ResolveCompatibleVariant(source, BuildVariants.Enhanced2X,
            [new("ROM/27/87.DAT", "default")]).Variant!.VariantKey);
        string output;
        using (var command = _db.CreateCommand())
        {
            command.CommandText = "SELECT object_sha256 FROM built_dat_variants WHERE variant_key=$key";
            command.Parameters.AddWithValue("$key", key);
            output = (string)command.ExecuteScalar()!;
        }
        var path = Path.Combine(_library.ObjectRoot, output[..2], output);
        File.WriteAllText(path, "corrupted since preview");
        Assert.False(evaluator.ResolveCompatibleVariant(source, BuildVariants.Enhanced2X,
            [new("ROM/27/87.DAT", "default")]).IsCompatible);
        Assert.Equal(1, evaluator.ObjectsHashed);
    }

    [Fact]
    public async Task SavedVariantsWithoutRecipeIdentityAreDefaultAndOtherRecipesNeverReuse()
    {
        var source = Source("recipes", "ROM/900/30.DAT");
        var occurrence = new RequiredVariantOccurrence("ROM/900/30.DAT", "default");
        var historical = await Save(source, "ROM/900/30.DAT", BuildVariants.Enhanced2X);
        var evaluator = _library.CreateCompatibilityEvaluator();
        Assert.Equal(EnhanceRecipes.DefaultIdentity, evaluator.ModelRecipes.Identity);
        Assert.Equal(historical, evaluator.ResolveCompatibleVariant(source, BuildVariants.Enhanced2X, [occurrence]).Variant!.VariantKey);

        // The run snapshot is passed explicitly. Under another recipe the historical Default output is
        // not reusable, while output recorded with that recipe's identity is.
        var custom = new EnhanceRecipes(new ModelRecipe("builtin:hdcube3"), new ModelRecipe("builtin:pbrify-v4", "builtin:texturedat2"));
        _library.ModelRecipes = custom;
        var customEvaluator = _library.CreateCompatibilityEvaluator();
        Assert.Equal(custom.Identity, customEvaluator.ModelRecipes.Identity);
        var rejected = customEvaluator.ResolveCompatibleVariant(source, BuildVariants.Enhanced2X, [occurrence]);
        Assert.False(rejected.IsCompatible);
        Assert.Equal("Saved variant used different model recipes", rejected.Status);
        Assert.Equal(0, _library.EnhancementQueuePreview().ReusableSourceCount);
        var matching = await Save(source, "ROM/900/30.DAT", BuildVariants.Enhanced2X, modelRecipeId: custom.Identity);
        _library.ActiveRecipe = BuildVariants.Enhanced2X;
        Assert.Equal(matching, _library.CreateCompatibilityEvaluator().ResolveCompatibleVariant(source, BuildVariants.Enhanced2X, [occurrence]).Variant!.VariantKey);
        Assert.Equal(1, _library.EnhancementQueuePreview().ReusableSourceCount);
        // Restoring the Default recipes restores the historical result without touching the saved rows.
        _library.ModelRecipes = EnhanceRecipes.Default;
        Assert.Equal(historical, _library.CreateCompatibilityEvaluator().ResolveCompatibleVariant(source, BuildVariants.Enhanced2X, [occurrence]).Variant!.VariantKey);
        var session = _library.CreateEnhancementCompatibilitySession();
        Assert.Equal(EnhanceRecipes.Default, session.ModelRecipes);
    }

    [Fact]
    public async Task OutputSavedBeforeTheTransparencyFixIsRedone()
    {
        // GitHub #13: textures built before the dither-aware alpha enlarged the original's checkerboard.
        var source = Source("before-alpha-fix", "ROM/900/32.DAT");
        var occurrence = new RequiredVariantOccurrence("ROM/900/32.DAT", "default");
        await Save(source, "ROM/900/32.DAT", BuildVariants.Enhanced2X, alphaRecipe: null);
        _library.ActiveRecipe = BuildVariants.Enhanced2X;
        var before = _library.CreateCompatibilityEvaluator().ResolveCompatibleVariant(
            source, BuildVariants.Enhanced2X, [occurrence]);
        Assert.False(before.IsCompatible);
        Assert.Equal("Saved variant predates the transparency fix", before.Status);
        var repairable = _library.CreateCompatibilityEvaluator().ResolveRepairableVariant(
            source, BuildVariants.Enhanced2X, [occurrence]);
        Assert.NotNull(repairable);
        Assert.True(File.Exists(repairable.ObjectPath) && File.Exists(repairable.ReportPath));
        Assert.Equal(repairable.ReportSha256, FileHash.Sha256(repairable.ReportPath));
        Assert.Equal(0, _library.EnhancementQueuePreview().ReusableSourceCount);

        var current = await Save(source, "ROM/900/32.DAT", BuildVariants.Enhanced2X);
        Assert.Equal(current, _library.CreateCompatibilityEvaluator().ResolveCompatibleVariant(
            source, BuildVariants.Enhanced2X, [occurrence]).Variant!.VariantKey);
        Assert.Equal(1, _library.EnhancementQueuePreview().ReusableSourceCount);
    }

    [Fact]
    public async Task CompatibilityIgnoresRecipesSavedInSettingsUnlessSuppliedExplicitly()
    {
        var source = Source("settings-independent", "ROM/900/31.DAT");
        var occurrence = new RequiredVariantOccurrence("ROM/900/31.DAT", "default");
        var historical = await Save(source, "ROM/900/31.DAT", BuildVariants.Enhanced2X);
        // A project root whose saved settings select a different recipe must not leak into Core answers.
        var projectRoot = Path.Combine(_root, "project");
        Directory.CreateDirectory(Path.Combine(projectRoot, "config"));
        File.Copy(Path.Combine(ProjectLocator.FindProjectRoot(), "config", "texture_policy_profiles.json"),
            Path.Combine(projectRoot, "config", "texture_policy_profiles.json"));
        var saved = new EnhanceRecipes(new ModelRecipe("builtin:texturedat2"), new ModelRecipe("builtin:hdcube3"));
        new ProcessingEngineSettings(projectRoot).SaveEnhanceRecipes(saved);
        Assert.Equal(saved, new ProcessingEngineSettings(projectRoot).ReadEnhanceRecipes());
        var evaluator = new SavedVariantCompatibility(_library.DatabasePath, _library.ObjectRoot, projectRoot);
        Assert.Equal(EnhanceRecipes.DefaultIdentity, evaluator.ModelRecipes.Identity);
        Assert.Equal(historical, evaluator.ResolveCompatibleVariant(source, BuildVariants.Enhanced2X, [occurrence]).Variant!.VariantKey);
        Assert.Equal(historical, _library.CreateCompatibilityEvaluator().ResolveCompatibleVariant(source, BuildVariants.Enhanced2X, [occurrence]).Variant!.VariantKey);
        // Only an explicit snapshot changes the answer.
        var explicitEvaluator = new SavedVariantCompatibility(_library.DatabasePath, _library.ObjectRoot, projectRoot, saved);
        Assert.False(explicitEvaluator.ResolveCompatibleVariant(source, BuildVariants.Enhanced2X, [occurrence]).IsCompatible);
    }

    [Fact]
    public async Task PythonProducedNonNullPolicyIdentityQualifiesInCSharpResolver()
    {
        var source = Source("python-policy-identity", "ROM/900/18.DAT");
        var key = await Save(source, "ROM/900/18.DAT", BuildVariants.Enhanced2X);

        using var command = _db.CreateCommand();
        command.CommandText = "SELECT provenance_json FROM built_dat_variants WHERE variant_key=$key";
        command.Parameters.AddWithValue("$key", key);
        using var provenance = JsonDocument.Parse((string)command.ExecuteScalar()!);
        Assert.Equal(SavedVariantTestEvidence.PolicyIdentity,
            provenance.RootElement.GetProperty("policyProfileSha256").GetString());

        var evaluator = _library.CreateCompatibilityEvaluator();
        var result = evaluator.ResolveCompatibleVariant(source, BuildVariants.Enhanced2X,
            [new("ROM/900/18.DAT", "default")]);
        Assert.Equal(key, result.Variant?.VariantKey);
    }

    [Fact]
    public async Task ActiveTreatmentControlsFinishedStateAndCompatibleContentCreatesNoQueueWork()
    {
        var source = Source("treatment-row", "ROM/900/17.DAT");
        await Save(source, "ROM/900/17.DAT", BuildVariants.Enhanced4X);
        var session = new LibraryBrowseSession();

        _library.ActiveRecipe = BuildVariants.Enhanced4X;
        var compatible = session.Prepare(_library, _library.ActiveRecipe);
        Assert.True(compatible.LogicalProgress["treatment-row"].IsFinished);
        var finishedQueue = _library.QueueSelectedEnhancements();
        Assert.Equal(1, finishedQueue.ReusableSourceCount);
        Assert.Equal(0, finishedQueue.QueuedSourceCount);

        _library.ActiveRecipe = BuildVariants.Standard2X;
        var incompatible = session.Prepare(_library, _library.ActiveRecipe);
        Assert.False(incompatible.LogicalProgress["treatment-row"].IsFinished);
        Assert.Equal(1, _library.EnhancementQueuePreview().QueuedSourceCount);

        _library.ActiveRecipe = BuildVariants.Enhanced4X;
        var compatibleAgain = session.Prepare(_library, _library.ActiveRecipe);
        Assert.True(compatibleAgain.LogicalProgress["treatment-row"].IsFinished);
        Assert.Equal(0, _library.QueueSelectedEnhancements().QueuedSourceCount);
    }


    [Fact]
    public async Task ExplicitUseRevalidatesSourcesAndOnlyThenChangesOutputChoice()
    {
        var source = Source("switch", "ROM/900/10.DAT");
        await Save(source, "ROM/900/10.DAT", BuildVariants.Enhanced4X, active: true);
        var target = await Save(source, "ROM/900/10.DAT", BuildVariants.Enhanced2X);
        _library.ActiveRecipe = BuildVariants.Enhanced2X;
        var before = Snapshot();
        var beforeUse = _library.EnhancementQueuePreview();
        Assert.Equal(1, beforeUse.ReusableSourceCount);
        Assert.Equal(1, beforeUse.ActivationRequiredSourceCount);
        Assert.Equal(before, Snapshot());
        File.WriteAllText(Path.Combine(_root, "ROM/900/10.DAT"), "changed");
        Assert.Throws<InvalidDataException>(() => _library.UseCompatibleSelectedVariants());
        Assert.Equal(before, Snapshot());
        File.WriteAllText(Path.Combine(_root, "ROM/900/10.DAT"), "switch");
        Assert.Equal(1, _library.UseCompatibleSelectedVariants());
        var afterUse = _library.EnhancementQueuePreview();
        Assert.Equal(1, afterUse.ReusableSourceCount);
        Assert.Equal(0, afterUse.ActivationRequiredSourceCount);
        Assert.Equal(0, _library.QueueSelectedEnhancements().QueuedSourceCount);
        using var command = _db.CreateCommand();
        command.CommandText = "SELECT variant_key FROM preferred_built_variants;";
        Assert.Equal(target, command.ExecuteScalar());
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM built_dat_variants"));
    }

    [Fact]
    public async Task MixedSelectionReportsOnlyCompatibleSavedTexturesThatNeedActivation()
    {
        var switchSource = Source("switch-mixed", "ROM/900/20.DAT");
        await Save(switchSource, "ROM/900/20.DAT", BuildVariants.Enhanced4X, active: true);
        var switchTarget = await Save(switchSource, "ROM/900/20.DAT", BuildVariants.Enhanced2X);
        var alreadyActiveSource = Source("active-mixed", "ROM/900/21.DAT");
        await Save(alreadyActiveSource, "ROM/900/21.DAT", BuildVariants.Enhanced2X, active: true);
        var unfinishedSource = Source("unfinished-mixed", "ROM/900/22.DAT");
        _library.ActiveRecipe = BuildVariants.Enhanced2X;

        var preview = _library.EnhancementQueuePreview();
        Assert.Equal(3, preview.SelectedSourceCount);
        Assert.Equal(2, preview.ReusableSourceCount);
        Assert.Equal(1, preview.ActivationRequiredSourceCount);
        Assert.Equal(1, preview.QueuedSourceCount);

        Assert.Equal(2, _library.UseCompatibleSelectedVariants());
        var queued = _library.QueueSelectedEnhancements();
        Assert.Equal(3, queued.SelectedSourceCount);
        Assert.Equal(2, queued.ReusableSourceCount);
        Assert.Equal(0, queued.ActivationRequiredSourceCount);
        Assert.Equal(1, queued.QueuedSourceCount);
        Assert.Equal(unfinishedSource, Assert.Single(_library.NextEnhancementBatch()).SourceDatSha256);
        Assert.Equal(2, _library.ImportedPackCandidates().Count);
        using var command = _db.CreateCommand();
        command.CommandText = "SELECT variant_key FROM preferred_built_variants WHERE source_dat_sha256=$source;";
        command.Parameters.AddWithValue("$source", switchSource);
        Assert.Equal(switchTarget, command.ExecuteScalar());
    }

    [Fact]
    public async Task ExplicitVerificationResetAlsoForgetsReadOnlyMemoryTrust()
    {
        var source = Source("reset-trust", "ROM/900/11.DAT");
        var key = await Save(source, "ROM/900/11.DAT", BuildVariants.Enhanced2X);
        Assert.True(_library.CreateCompatibilityEvaluator().ResolveCompatibleVariant(source,
            BuildVariants.Enhanced2X, [new("ROM/900/11.DAT", "default")]).IsCompatible);
        using var command = _db.CreateCommand();
        command.CommandText = "SELECT object_sha256 FROM built_dat_variants WHERE variant_key=$key";
        command.Parameters.AddWithValue("$key", key);
        var sha = (string)command.ExecuteScalar()!;
        var path = Path.Combine(_library.ObjectRoot, sha[..2], sha);
        var stamp = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, "damaged!"); // Same byte count and restored stamp: explicit Deep Verify must override trust.
        File.SetLastWriteTimeUtc(path, stamp);
        _library.ForgetObjectVerifications();
        Assert.False(_library.CreateCompatibilityEvaluator().ResolveCompatibleVariant(source,
            BuildVariants.Enhanced2X, [new("ROM/900/11.DAT", "default")]).IsCompatible);
    }

    [Fact]
    public async Task BrowseSessionPreservesSubsetRequirementsAndInvalidatesAtExplicitBoundaries()
    {
        var source = Source("normal", "ROM/900/12.DAT");
        AddOccurrence("other-policy", "ROM/900/13.DAT", source, "other");
        AddOccurrence("shared-occurrence", "ROM/27/87.DAT", source);
        await Save(source, "ROM/900/12.DAT", BuildVariants.Enhanced2X);
        _library.ActiveRecipe = BuildVariants.Enhanced2X;
        var session = new LibraryBrowseSession();
        var view = session.Prepare(_library, _library.ActiveRecipe);
        for (var mask = 0; mask < 8; mask++)
        {
            var ids = new[] { "normal", "other-policy", "shared-occurrence" };
            for (var i = 0; i < ids.Length; i++)
                Sql("UPDATE selections SET selected=$selected WHERE node_id=$id", ("$id", ids[i]), ("$selected", (mask >> i) & 1));
            Assert.Equal(_library.EnhancementQueuePreview(), view.Selection(_library).Preview);
            Assert.Equal(_library.SelectionSummary().SelectedPathCount, view.Selection(_library).Summary.SelectedPathCount);
            Assert.Equal(_library.LogicalNodes(), view.Selection(_library).Nodes());
        }
        Sql("UPDATE locations SET enabled=0");
        var disabled = session.Prepare(_library, _library.ActiveRecipe, refreshAvailability: true);
        Assert.Equal(0, disabled.LibraryProgress.PathCount);
        Assert.Equal(0, disabled.Selection(_library).Summary.SelectedPathCount);
        Sql("UPDATE locations SET enabled=1");
        var restored = session.Prepare(_library, _library.ActiveRecipe, refreshAvailability: true);
        Assert.Equal(view.LibraryProgress, restored.LibraryProgress);
        _library.ClearLogicalSelections();
        Sql("INSERT INTO selections VALUES('normal',1,'now')");
        Assert.Equal(1, restored.Selection(_library).Preview.ReusableSourceCount);
        // Browsing trusts established state. Explicit use must still catch a changed source.
        File.WriteAllText(Path.Combine(_root, "ROM/900/12.DAT"), "changed");
        Assert.Throws<InvalidDataException>(() => _library.UseCompatibleSelectedVariants());
        Sql("DELETE FROM built_dat_variants");
        Assert.Equal(1, restored.Selection(_library).Preview.ReusableSourceCount);
        var refreshed = session.Prepare(_library, _library.ActiveRecipe, refreshEvidence: true);
        Assert.Equal(0, refreshed.Selection(_library).Preview.ReusableSourceCount);
    }

    [Fact]
    public async Task HistoricalEvidenceIsNotRecoveredByOpeningReports()
    {
        var source = Source("historical-no-evidence", "ROM/900/15.DAT");
        await Save(source, "ROM/900/15.DAT", BuildVariants.Enhanced2X, active: true, evidence: false);
        _library.ActiveRecipe = BuildVariants.Enhanced2X;
        _library.ForgetObjectVerifications();
        var before = Snapshot();
        var evaluator = _library.CreateCompatibilityEvaluator();
        Assert.False(evaluator.ResolveCompatibleVariant(source, _library.ActiveRecipe,
            [new("ROM/900/15.DAT", "default")]).IsCompatible);
        Assert.Equal(0, evaluator.ReportsParsed);
        Assert.Equal(0, evaluator.ObjectsHashed);
        Assert.Equal(0, _library.EnhancementQueuePreview().ReusableSourceCount);
        Assert.Equal(0, _library.UseCompatibleSelectedVariants());
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM built_dat_variants"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM active_built_recipes"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM preferred_built_variants"));
        Assert.Equal(before, Snapshot());
    }

    [Theory]
    [InlineData("version")]
    [InlineData("report-binding")]
    [InlineData("validation")]
    public async Task UnsupportedOrIncoherentEvidenceFailsWithoutReportReads(string damage)
    {
        var source = Source("damaged-evidence", "ROM/900/16.DAT");
        var key = await Save(source, "ROM/900/16.DAT", BuildVariants.Enhanced2X);
        using var command = _db.CreateCommand();
        command.CommandText = "SELECT provenance_json FROM built_dat_variants WHERE variant_key=$key";
        command.Parameters.AddWithValue("$key", key);
        var json = System.Text.Json.Nodes.JsonNode.Parse((string)command.ExecuteScalar()!)!;
        var evidence = json["compatibilityEvidence"]!;
        if (damage == "version") evidence["Version"] = 999;
        if (damage == "report-binding") evidence["ReportSha256"] = new string('0', 64);
        if (damage == "validation") evidence["Facts"]!["ValidationPassed"] = false;
        var changed = json.ToJsonString();
        Sql("UPDATE built_dat_variants SET provenance_json=$json,variant_key=$newKey WHERE variant_key=$key",
            ("$json", changed), ("$newKey", Hash(changed)), ("$key", key));
        _library.ForgetObjectVerifications();
        var evaluator = _library.CreateCompatibilityEvaluator();
        Assert.False(evaluator.ResolveCompatibleVariant(source, BuildVariants.Enhanced2X,
            [new("ROM/900/16.DAT", "default")]).IsCompatible);
        Assert.Equal(0, evaluator.ReportsParsed);
        Assert.Equal(0, evaluator.ObjectsHashed);
    }

    [Theory]
    [InlineData("missing", null, null)]
    [InlineData("corrupt", null, null)]
    [InlineData(null, "environment=custom:other;everything-else=builtin:hdcube3", null)]
    [InlineData(null, null, BuildReport.CurrentAlphaRecipe)]
    public async Task OnlyIntactOutputThatLacksNothingButTheTransparencyFixIsRepairable(
        string? damage, string? modelRecipe, string? alphaRecipe)
    {
        var source = Source("not-repairable", "ROM/900/33.DAT");
        await Save(source, "ROM/900/33.DAT", BuildVariants.Enhanced2X, damage: damage,
            modelRecipeId: modelRecipe, alphaRecipe: alphaRecipe);
        _library.ForgetObjectVerifications();
        Assert.Null(_library.CreateCompatibilityEvaluator().ResolveRepairableVariant(
            source, BuildVariants.Enhanced2X, [new("ROM/900/33.DAT", "default")]));
    }

    private string Source(string node, string path, string policy = "default", bool exists = true)
    {
        var hash = Hash(node);
        _sourceContents[hash] = node;
        AddOccurrence(node, path, hash, policy, exists);
        return hash;
    }
    private void AddOccurrence(string node, string path, string hash, string policy = "default", bool exists = true)
    {
        if (exists)
        {
            var sourcePath = Path.Combine(_root, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
            File.WriteAllText(sourcePath, _sourceContents[hash]);
        }
        Sql("INSERT INTO logical_nodes(id,parent_id,kind,label,sort_key) VALUES($node,'root','content',$node,$node); INSERT INTO selections VALUES($node,1,'now');", ("$node", node));
        Sql("INSERT INTO installation_inventory(location_id,relative_path,file_ids,exists_on_disk,sha256) VALUES('game',$path,'[]',$exists,$hash);", ("$path", path), ("$exists", exists ? 1 : 0), ("$hash", hash));
        Sql("INSERT INTO logical_location_path_membership VALUES($node,'game',$path,$policy);", ("$node", node), ("$path", path), ("$policy", policy));
    }
    private async Task<string> Save(string source, string path, string recipe, bool active = false,
        string? damage = null, bool evidence = true, string? modelRecipeId = null,
        string? alphaRecipe = BuildReport.CurrentAlphaRecipe)
    {
        var entry = (++_entry).ToString();
        var outputPath = Path.Combine(_root, "output-" + entry);
        File.WriteAllText(outputPath, "output " + entry);
        var output = await _library.PutObjectAsync(outputPath);
        var reportPath = Path.Combine(_root, "report-" + entry);
        File.WriteAllText(reportPath, JsonSerializer.Serialize(new BuildReport
        {
            PolicyMode = "default",
            PolicyProfileSha256 = SavedVariantTestEvidence.PolicyIdentity,
            RestorationRecipe = ProcessReport.RefinedFourXRecipe, AlphaRecipe = alphaRecipe, ModelRecipeId = modelRecipeId,
            Status = "completed", Variant = recipe, Scale = BuildVariants.RequestedScale(recipe),
            SourceSha256 = source, SourceSha256AfterBuild = source, SourceHashMatches = true,
            SourceRelativePath = path,
            OutputDat = "Z:/deleted-temporary-workspace/output.dat", OutputSha256 = output.Sha256, OutputBytes = output.ByteCount,
            ValidationPassed = true, Validation = new BuildValidation { UntouchedBlocksByteExact = true,
                GateZeroBPassed = true, AlphaExactAfterQuantization = true, AllReplacementsSingleMip = true },
        }));
        var report = await _library.PutObjectAsync(reportPath);
        var provenance = JsonSerializer.Serialize(new { source = "cumulative-enhance", entryId = entry,
            sourceDatSha256 = source, outputSha256 = output.Sha256, reportSha256 = report.Sha256,
            recipeId = recipe, restorationRecipe = ProcessReport.RefinedFourXRecipe, alphaRecipe, modelRecipeId, policyMode = "default",
            policyProfileSha256 = SavedVariantTestEvidence.PolicyIdentity,
            compatibilityEvidence = evidence ? VariantCompatibilityEvidence.FromReport(
                JsonSerializer.Deserialize<BuildReport>(File.ReadAllText(report.Path))!, report.Sha256) : null });
        var key = Hash(provenance);
        Sql("INSERT INTO built_dat_variants VALUES($key,$source,$json,$output,1);", ("$key", key), ("$source", source), ("$json", provenance), ("$output", output.Sha256));
        if (active) Sql("INSERT OR REPLACE INTO active_built_recipes VALUES($source,$recipe,'default',$key); INSERT OR REPLACE INTO preferred_built_variants VALUES($source,$key);", ("$source", source), ("$recipe", recipe), ("$key", key));
        if (damage == "missing") File.Delete(output.Path);
        if (damage == "corrupt") File.WriteAllText(output.Path, "corrupt");
        return key;
    }
    private void Sql(string sql, params (string Name, object Value)[] values)
    {
        using var command = _db.CreateCommand(); command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }
    private long Scalar(string sql)
    { using var command = _db.CreateCommand(); command.CommandText = sql; return Convert.ToInt64(command.ExecuteScalar()); }
    private string Snapshot()
    {
        var text = new StringBuilder();
        foreach (var table in new[] { "installation_inventory", "logical_location_path_membership", "selections", "built_dat_variants", "active_built_recipes", "preferred_built_variants", "verified_objects", "enhancement_queue" })
        {
            using var command = _db.CreateCommand(); command.CommandText = "SELECT * FROM " + table + " ORDER BY 1,2";
            using var reader = command.ExecuteReader();
            while (reader.Read()) for (var i = 0; i < reader.FieldCount; i++) text.Append(reader.GetValue(i)).Append('|');
        }
        return Hash(text.ToString());
    }
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    public void Dispose() { _db.Dispose(); _library.Dispose(); Directory.Delete(_root, true); }
}
