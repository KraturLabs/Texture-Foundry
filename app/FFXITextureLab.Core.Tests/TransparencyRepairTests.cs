using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FFXITextureLab.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FFXITextureLab.Core.Tests;

/// <summary>GitHub #13, Update textures: every saved DAT gets the transparency fix, the older one goes, and the game
/// reads the new one.</summary>
public sealed class TransparencyRepairTests : IDisposable
{
    private const string Default = EnhanceRecipes.DefaultIdentity;
    private const string OtherModels = "environment=builtin:pbrify-v4;everything-else=custom-span";
    private const string FourX = BuildVariants.Standard4XSinglePass;
    private const string TwoX = BuildVariants.Standard2X;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "texture-update-" + Guid.NewGuid().ToString("N"));
    private readonly FederatedLibrary _library;
    private readonly SqliteConnection _db;
    private int _entry;

    public TransparencyRepairTests()
    {
        _library = new FederatedLibrary(_root);
        _db = new SqliteConnection($"Data Source={_library.DatabasePath};Pooling=False");
        _db.Open();
        Sql("INSERT INTO locations(id,display_name,game_root,enabled,table_fingerprint,updated_at_utc) VALUES('game00','Game',$root,1,'known','2026-09-17T00:00:00.0000000+00:00');", ("$root", _root));
        Sql("INSERT INTO logical_nodes VALUES('family:environment',NULL,'family','World Areas','0');");
        Sql("INSERT INTO logical_nodes VALUES('region:bastok','family:environment','region','Bastok','0');");
    }

    [Fact]
    public async Task EverySavedDetailAndModelIsOfferedWithoutBeingSelected()
    {
        var a = Source("ROM/1/1.DAT");
        var b = Source("ROM/1/2.DAT");
        var gone = Source("ROM/1/3.DAT");
        var damaged = Source("ROM/1/4.DAT");
        var fourX = await Save(a, "ROM/1/1.DAT", FourX);
        var twoX = await Save(a, "ROM/1/1.DAT", TwoX);
        var models = await Save(a, "ROM/1/1.DAT", FourX, OtherModels);
        await Save(b, "ROM/1/2.DAT", FourX);
        await Save(b, "ROM/1/2.DAT", FourX, fixedAlpha: true);
        await Save(gone, "ROM/1/3.DAT", FourX);
        File.Delete(Path.Combine(_root, "ROM", "1", "3.DAT"));
        File.WriteAllText(ObjectPath(ObjectOf(await Save(damaged, "ROM/1/4.DAT", FourX))), "cut");

        var plan = _library.PlanTransparencyRepair();

        Assert.Equal(new[] { fourX, twoX, models }.Order(), plan.Items.Select(item => item.VariantKey).Order());
        Assert.Equal(1, plan.SupersededCount);   // (2.DAT was already updated)
        Assert.True(plan.HasWork);
    }

    [Fact]
    public async Task UpdatingKeepsEveryChoiceAndLeavesNothingOfTheOlderFiles()
    {
        var a = Source("ROM/1/1.DAT");
        var b = Source("ROM/1/2.DAT");
        var fourX = await Save(a, "ROM/1/1.DAT", FourX);
        var twoX = await Save(a, "ROM/1/1.DAT", TwoX, active: true);   // (2x is what this DAT uses)
        var untouched = await Save(b, "ROM/1/2.DAT", FourX, fixedAlpha: true, active: true);
        var pack = _library.RecordTexturePackForRun(FourX, Default, new TextureSetLabels(Path.Combine(_root, "none")))!;
        var before = await _library.MaterializeLocationPackViewAsync("game00", _library.StagingCandidates("game00"));
        var olderFiles = new[] { fourX, twoX }.SelectMany(key => new[] { ObjectPath(ObjectOf(key)), ObjectPath(ReportOf(key)) }).ToArray();
        Assert.All(olderFiles, file => Assert.True(File.Exists(file)));
        var worker = new Worker();
        var runner = new TransparencyRepairRunner(_library, worker);

        var result = await runner.UpdateAsync(_library.PlanTransparencyRepair().Items);

        Assert.Equal(new TransparencyRepairResult(2, 0, 0, false, false, null), result);
        Assert.All(olderFiles, file => Assert.True(File.Exists(file)));
        worker.OnCarry = builds =>
        {
            // The maps are read from both files, so both must still be there.
            Assert.Equal(2, builds.Count);
            Assert.All(builds, build => Assert.True(File.Exists(ObjectPath(build.ObjectSha256)) && File.Exists(build.CurrentObjectPath)));
        };
        var removed = await runner.RemoveSupersededAsync();

        Assert.Equal((2, 4), (removed.BuildsDeleted, removed.ObjectsDeleted));
        Assert.Equal(1, worker.CarryCount);
        Assert.All(olderFiles, file => Assert.False(File.Exists(file)));
        Assert.Equal(3L, Scalar("SELECT COUNT(*) FROM built_dat_variants"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM built_dat_variants WHERE json_extract(provenance_json,'$.alphaRecipe') IS NULL"));
        Assert.True(File.Exists(ObjectPath(ObjectOf(untouched))));
        // 1.DAT still uses its 2x, now the updated one; the pack and its name stay.
        Assert.Equal(TwoX, Scalar($"SELECT json_extract(v.provenance_json,'$.recipeId') FROM active_built_recipes a JOIN built_dat_variants v ON v.variant_key=a.variant_key WHERE a.source_dat_sha256='{a}' AND a.recipe_id='{TwoX}'"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM preferred_built_variants WHERE variant_key NOT IN (SELECT variant_key FROM built_dat_variants)"));
        Assert.Equal(pack.Id, _library.ActiveTexturePackId);
        Assert.False(_library.PlanTransparencyRepair().HasWork);

        // The game's folder: rebuilt with the updated file, and the older one's links (the last copy) go.
        var olderView = Path.Combine(before.GenerationRoot, "game00", "ROM", "1", "1.DAT");
        olderView = File.Exists(olderView) ? olderView : Directory.EnumerateFiles(before.GenerationRoot, "1.DAT", SearchOption.AllDirectories).Single();
        Assert.StartsWith("older", File.ReadAllText(olderView));   // (a game that was still open would go on reading it)
        var candidates = _library.StagingCandidates("game00");
        Assert.False(_library.CurrentLocationPackMatchesCandidates("game00", candidates));
        var after = await _library.MaterializeLocationPackViewAsync("game00", candidates);
        _library.PruneSupersededLocationGenerations("game00", after.GenerationRoot);
        Assert.False(Directory.Exists(before.GenerationRoot));
        Assert.StartsWith("updated", File.ReadAllText(Directory.EnumerateFiles(after.GenerationRoot, "1.DAT", SearchOption.AllDirectories).Single()));
        await _library.DeepVerifyLibraryObjectsAsync();
        Assert.Empty(worker.Problems);
    }

    [Fact]
    public async Task AnOlderFileStaysWhileAnythingStillNeedsIt()
    {
        // Two DATs share one older file (same bytes), and only one was updated.
        var a = Source("ROM/1/1.DAT");
        var b = Source("ROM/1/2.DAT");
        var shared = await Save(a, "ROM/1/1.DAT", FourX, content: "older shared");
        await Save(a, "ROM/1/1.DAT", FourX, fixedAlpha: true);
        await Save(b, "ROM/1/2.DAT", FourX, content: "older shared");
        var sharedFile = ObjectPath(ObjectOf(shared));
        Assert.Equal(1, (await new TransparencyRepairRunner(_library, new Worker()).RemoveSupersededAsync()).BuildsDeleted);
        Assert.True(File.Exists(sharedFile));

        // An updated file that was damaged since is no replacement, even at the same size.
        var c = Source("ROM/1/3.DAT");
        var older = await Save(c, "ROM/1/3.DAT", FourX);
        var updated = ObjectPath(ObjectOf(await Save(c, "ROM/1/3.DAT", FourX, fixedAlpha: true)));
        File.WriteAllText(updated, new string('x', (int)new FileInfo(updated).Length));
        Assert.Equal(0, (await new TransparencyRepairRunner(_library, new Worker()).RemoveSupersededAsync()).BuildsDeleted);
        Assert.True(File.Exists(ObjectPath(ObjectOf(older))));
    }

    [Fact]
    public async Task NothingIsDeletedWhenTheNormalMapsCannotBeKept()
    {
        var a = Source("ROM/1/1.DAT");
        var older = await Save(a, "ROM/1/1.DAT", FourX);
        await Save(a, "ROM/1/1.DAT", FourX, fixedAlpha: true);
        var worker = new Worker { OnCarry = _ => throw new InvalidOperationException("The worker stopped.") };
        await Assert.ThrowsAsync<InvalidOperationException>(() => new TransparencyRepairRunner(_library, worker).RemoveSupersededAsync());
        Assert.True(File.Exists(ObjectPath(ObjectOf(older))));
        Assert.Equal(1, _library.PlanTransparencyRepair().SupersededCount);   // (offered again)
    }

    [Theory]
    [InlineData("refused", 0, 1, 0, false)]                 // can't be updated: Enhance has to, so it isn't offered again
    [InlineData("[Errno 13] in use", 0, 0, 1, true)]
    [InlineData("crash", 0, 0, 1, true)]
    [InlineData("damaged", 0, 1, 0, false)]
    public async Task ADatThatCannotBeUpdatedKeepsItsOlderFile(string problem, int updated, int declined, int failed, bool offeredAgain)
    {
        var a = Source("ROM/1/1.DAT");
        var older = await Save(a, "ROM/1/1.DAT", FourX, active: true);
        var runner = new TransparencyRepairRunner(_library, new Worker { Problem = problem });
        var result = await runner.UpdateAsync(_library.PlanTransparencyRepair().Items);
        Assert.Equal((updated, declined, failed), (result.Updated, result.Declined, result.Failed));
        Assert.Equal(0, (await runner.RemoveSupersededAsync()).BuildsDeleted);
        Assert.True(File.Exists(ObjectPath(ObjectOf(older))));
        Assert.Equal(older, Scalar("SELECT variant_key FROM preferred_built_variants"));
        Assert.Equal(offeredAgain, _library.PlanTransparencyRepair().HasWork);
    }

    [Fact]
    public async Task StoppingOrAFullDriveKeepsWhatWasDone()
    {
        for (var file = 1; file <= 3; file++)
            await Save(Source($"ROM/1/{file}.DAT"), $"ROM/1/{file}.DAT", FourX);
        using var stop = new CancellationTokenSource();
        var worker = new Worker { AfterBatch = stop.Cancel };
        var stopped = await new TransparencyRepairRunner(_library, worker, batchSize: 1)
            .UpdateAsync(_library.PlanTransparencyRepair().Items, null, stop.Token);
        // (the batch in hand when Stop was pressed may or may not be saved; nothing after it runs)
        Assert.True(stopped.Stopped);
        Assert.Equal(1, worker.BatchCount);
        Assert.Equal(3 - stopped.Updated, _library.PlanTransparencyRepair().Items.Count);

        var full = await new TransparencyRepairRunner(_library, new Worker()) { FreeSpace = () => 1 << 20 }
            .UpdateAsync(_library.PlanTransparencyRepair().Items);
        Assert.True(full.OutOfSpace);
        Assert.Equal(0, full.Updated);

        var rest = _library.PlanTransparencyRepair().Items.Count;
        Assert.Equal(rest, (await new TransparencyRepairRunner(_library, new Worker()) { FreeSpace = () => null }
            .UpdateAsync(_library.PlanTransparencyRepair().Items)).Updated);
        Assert.Empty(_library.PlanTransparencyRepair().Items);
    }

    private string Source(string path)
    {
        var hash = Hash("source " + path);
        var file = Path.Combine(_root, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "source " + path);
        Sql("INSERT INTO installation_inventory(location_id,relative_path,file_ids,exists_on_disk,sha256) VALUES('game00',$path,'[]',1,$hash);", ("$path", path), ("$hash", hash));
        Sql("INSERT INTO logical_location_path_membership VALUES('region:bastok','game00',$path,'default');", ("$path", path));
        return hash;
    }

    private async Task<string> Save(string source, string path, string recipe, string models = Default, bool fixedAlpha = false,
        bool active = false, string? content = null)
    {
        var alphaRecipe = fixedAlpha ? BuildReport.CurrentAlphaRecipe : null;
        var entry = (++_entry).ToString();
        var output = await Put("output-" + entry, content ?? $"{(fixedAlpha ? "updated" : "older")} {entry}");
        var reportJson = Report(source, path, recipe, models, alphaRecipe, "Z:/gone/output.dat", output);
        var report = await Put("report-" + entry, reportJson);
        var provenance = JsonSerializer.Serialize(new { source = "cumulative-enhance", entryId = entry,
            sourceDatSha256 = source, outputSha256 = output.Sha256, reportSha256 = report.Sha256,
            recipeId = recipe, restorationRecipe = ProcessReport.RefinedFourXRecipe, alphaRecipe, modelRecipeId = models,
            policyMode = "default", policyProfileSha256 = SavedVariantTestEvidence.PolicyIdentity,
            compatibilityEvidence = VariantCompatibilityEvidence.FromReport(JsonSerializer.Deserialize<BuildReport>(reportJson)!, report.Sha256) },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var key = Hash(provenance);
        Sql("INSERT INTO built_dat_variants VALUES($key,$source,$json,$output,1);", ("$key", key), ("$source", source), ("$json", provenance), ("$output", output.Sha256));
        if (active) Sql("INSERT OR REPLACE INTO active_built_recipes VALUES($source,$recipe,'default',$key); INSERT OR REPLACE INTO preferred_built_variants VALUES($source,$key);", ("$source", source), ("$recipe", recipe), ("$key", key));
        return key;
    }

    private static string Report(string source, string path, string recipe, string? models, string? alphaRecipe, string dat,
        LibraryObject output) => JsonSerializer.Serialize(new BuildReport
    {
        PolicyMode = "default", PolicyProfileSha256 = SavedVariantTestEvidence.PolicyIdentity,
        RestorationRecipe = ProcessReport.RefinedFourXRecipe, AlphaRecipe = alphaRecipe, ModelRecipeId = models,
        Status = "completed", Variant = recipe, Scale = BuildVariants.RequestedScale(recipe),
        SourceSha256 = source, SourceSha256AfterBuild = source, SourceHashMatches = true, SourceRelativePath = path,
        OutputDat = dat, OutputSha256 = output.Sha256, OutputBytes = output.ByteCount,
        ValidationPassed = true, Validation = new BuildValidation { UntouchedBlocksByteExact = true,
            GateZeroBPassed = true, AlphaExactAfterQuantization = true, AllReplacementsSingleMip = true },
    });

    private Task<LibraryObject> Put(string name, string content)
    {
        var file = Path.Combine(_root, name);
        File.WriteAllText(file, content);
        return _library.PutObjectAsync(file);
    }

    private string ObjectPath(string sha) => Path.Combine(_library.ObjectRoot, sha[..2], sha);
    private string ObjectOf(string key) => (string)Scalar($"SELECT object_sha256 FROM built_dat_variants WHERE variant_key='{key}'")!;
    private string ReportOf(string key) => (string)Scalar($"SELECT json_extract(provenance_json,'$.reportSha256') FROM built_dat_variants WHERE variant_key='{key}'")!;
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private object? Scalar(string sql)
    {
        using var command = _db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private void Sql(string sql, params (string Name, object Value)[] parameters)
    {
        using var command = _db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _db.Dispose();
        _library.Dispose();
        Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Writes "updated" files and reports the way the Python worker does.</summary>
    private sealed class Worker : ICumulativeEnhancementWorker
    {
        public string? Problem { get; init; }
        public Action? AfterBatch { get; init; }
        public Action<IReadOnlyList<SupersededBuild>>? OnCarry { get; set; }
        public int CarryCount { get; private set; }
        public int BatchCount { get; private set; }
        public List<string> Problems { get; } = [];

        public Task<IReadOnlyList<BuildBatchWorkerResult>> RepairAlphaManyAsync(IReadOnlyList<AlphaRepairRequest> requests,
            string resultPath, string variant, IProgress<WorkerProgressEvent>? batchProgress = null, CancellationToken cancellationToken = default)
        {
            BatchCount++;
            if (Problem == "crash") throw new InvalidOperationException("The worker stopped.");
            var results = requests.Select(request =>
            {
                if (Problem is not null and not "damaged")
                    return new BuildBatchWorkerResult(request.Manifest, false, null, null, variant, null, Problem);
                var saved = JsonSerializer.Deserialize<BuildReport>(File.ReadAllText(request.Saved.ReportPath))!;
                if (saved.Variant != variant || saved.AlphaRecipe is not null) Problems.Add(request.Manifest.SourceRelativePath);
                var dat = Path.Combine(request.Manifest.WorkspacePath, "artifacts", "output.DAT");
                File.WriteAllText(dat, "updated " + request.Saved.ObjectSha256);
                var output = new LibraryObject(FileHash.Sha256(dat), new FileInfo(dat).Length, dat);
                if (Problem == "damaged") File.WriteAllText(dat, "something else entirely, of another length than promised " + request.Saved.ObjectSha256);
                var report = Path.Combine(request.Manifest.WorkspacePath, "artifacts", "build-report.json");
                File.WriteAllText(report, Report(saved.SourceSha256, saved.SourceRelativePath, variant, saved.ModelRecipeId,
                    BuildReport.CurrentAlphaRecipe, dat, output));
                return new BuildBatchWorkerResult(request.Manifest, true, report, null, variant, "Updated.", null);
            }).ToArray();
            AfterBatch?.Invoke();
            return Task.FromResult<IReadOnlyList<BuildBatchWorkerResult>>(results);
        }

        public Task CarryOverNormalMapsAsync(string storeRoot, IReadOnlyList<SupersededBuild> builds, string jobPath,
            IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        {
            CarryCount++;
            OnCarry?.Invoke(builds);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<AnalysisBatchWorkerResult>> AnalyzeManyAsync(IReadOnlyList<JobManifest> manifests, string resultPath,
            IProgress<string>? progress = null, IProgress<WorkerProgressEvent>? batchProgress = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Updating never analyzes.");

        public Task<IReadOnlyList<ProcessBatchWorkerResult>> ProcessManyAsync(IReadOnlyList<JobManifest> manifests, string resultPath, string variant,
            IProgress<string>? progress = null, IProgress<WorkerProgressEvent>? batchProgress = null, CancellationToken cancellationToken = default,
            string gpuWorkloadMode = GpuWorkloadModes.FullSpeed, string? gpuWorkloadControlPath = null,
            string? stopAfterCurrentDatControlPath = null, bool directBuild = false, EnhanceRecipes? enhanceRecipes = null) =>
            throw new InvalidOperationException("Updating never uses the AI.");

        public Task<IReadOnlyList<BuildBatchWorkerResult>> BuildManyAsync(IReadOnlyList<JobManifest> manifests, string resultPath, string variant,
            IProgress<string>? progress = null, IProgress<WorkerProgressEvent>? batchProgress = null, CancellationToken cancellationToken = default,
            bool directBuild = false) => throw new InvalidOperationException("Updating never rebuilds from images.");
    }
}
