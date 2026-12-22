using System.Buffers.Binary;
using System.Text.Json;
using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class CumulativeEnhancementRunnerTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"ffxi-cumulative-runner-{Guid.NewGuid():N}");

    [Fact]
    public async Task FreshQueueCompletesOnFirstAttemptAfterScanPolicyIsPersisted()
    {
        using var library = await CreateQueuedLibraryAsync("first-attempt", 1);
        Assert.Null(Assert.Single(library.NextEnhancementBatch()).ScanPolicy);
        var worker = new SuccessfulWorker();
        var runner = new CumulativeEnhancementRunner(library, worker);

        var result = await runner.RunNextBatchAsync(batchSize: 1);

        Assert.Equal(1, result.Attempted);
        Assert.Equal(1, result.Completed);
        Assert.Equal(0, result.Failed);
        Assert.Equal(0, result.Queue.CompletedSourceCount);
        Assert.Equal(0, result.Queue.QueuedSourceCount);
        Assert.Equal(0, result.Queue.FailedSourceCount);
        Assert.True(worker.DirectProcessObserved);
        Assert.True(worker.DirectBuildObserved);
    }

    [Fact]
    public async Task ExactValidationFailureIsAttributedOnlyToTheOffendingDat()
    {
        using var library = await CreateQueuedLibraryAsync("build-isolation", 2);
        var runner = new CumulativeEnhancementRunner(
            library,
            new SuccessfulWorker(invalidBuildPath: "ROM/1/1.DAT"));

        var result = await runner.RunNextBatchAsync(batchSize: 2);

        Assert.Equal(2, result.Attempted);
        Assert.Equal(1, result.Completed);
        Assert.Equal(1, result.Failed);
        Assert.Equal(0, result.Queue.CompletedSourceCount);
        Assert.Equal(1, result.Queue.FailedSourceCount);
        var failure = Assert.IsType<EnhancementFailureDetail>(library.LatestEnhancementFailure());
        Assert.Equal("ROM/1/1.DAT", failure.RelativePath);
        Assert.Contains("exact validation", failure.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("hash does not match", failure.Error, StringComparison.OrdinalIgnoreCase);
    }


    [Fact]
    public async Task ExecutionRechecksStaleQueueAndSkipsACompatibleSavedVariant()
    {
        using var library = await CreateQueuedLibraryAsync("late-reuse", 1);
        var item = Assert.Single(library.NextEnhancementBatch());
        var worker = new SuccessfulWorker();
        var runner = new CumulativeEnhancementRunner(library, worker);
        Assert.Equal(1, (await runner.RunNextBatchAsync()).Completed);
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={library.DatabasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO enhancement_queue(source_dat_sha256,recipe_id,relative_path,location_id,source_path,state,policy_mode,updated_at_utc) VALUES($source,$recipe,$path,$location,$file,'queued','default','now');";
        command.Parameters.AddWithValue("$source", item.SourceDatSha256);
        command.Parameters.AddWithValue("$recipe", item.RecipeId);
        command.Parameters.AddWithValue("$path", item.RelativePath);
        command.Parameters.AddWithValue("$location", item.LocationId);
        command.Parameters.AddWithValue("$file", item.SourcePath);
        command.ExecuteNonQuery();
        var reused = await runner.RunNextBatchAsync();
        Assert.Equal(0, reused.Completed);
        Assert.Equal(0, reused.Failed);
        Assert.Empty(library.NextEnhancementBatch());
        Assert.Equal(1, worker.ProcessInvocationCount);
        Assert.Equal(1, worker.BuildInvocationCount);
    }

    [Theory]
    [InlineData("repaired", 0)]
    [InlineData("declined", 1)]
    [InlineData("crashed", 1)]
    [InlineData("invalid", 1)]
    public async Task SavedOutputFromBeforeTheTransparencyFixIsRepairedOrElseEnhancedAsUsual(string repair, int processed)
    {
        // GitHub #13: the first run saves output without the transparency recipe, as 1.1.7 did.
        using var library = await CreateQueuedLibraryAsync("repair-" + repair, 1);
        var item = Assert.Single(library.NextEnhancementBatch());
        Assert.Equal(1, (await new CumulativeEnhancementRunner(library, new SuccessfulWorker()).RunNextBatchAsync()).Completed);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={library.DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT provenance_json FROM built_dat_variants;";
            var json = System.Text.Json.Nodes.JsonNode.Parse((string)command.ExecuteScalar()!)!.AsObject();
            json["alphaRecipe"] = null;
            var older = json.ToJsonString();
            command.CommandText = "DELETE FROM active_built_recipes; DELETE FROM preferred_built_variants; UPDATE built_dat_variants SET provenance_json=$json,variant_key=$key;";
            command.Parameters.AddWithValue("$json", older);
            command.Parameters.AddWithValue("$key", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(older))).ToLowerInvariant());
            command.ExecuteNonQuery();
        }
        library.SetLogicalSelection("region:test", true);
        Assert.Equal(1, library.QueueSelectedEnhancements().QueuedSourceCount);

        var worker = new SuccessfulWorker(repair: repair);
        var result = await new CumulativeEnhancementRunner(library, worker).RunNextBatchAsync();

        Assert.Equal((1, 0), (result.Completed, result.Failed));
        Assert.Equal(1, worker.RepairRequestCount);
        Assert.Equal((processed, processed), (worker.ProcessInvocationCount, worker.BuildInvocationCount));
        Assert.True(library.CreateCompatibilityEvaluator().ResolveCompatibleVariant(item.SourceDatSha256, item.RecipeId,
            [new(item.RelativePath, EnhancementPolicies.Default)]).IsCompatible);
    }

    [Fact]
    public async Task ChangedSourceAtExecutionFailsOnlyThatSource()
    {
        using var library = await CreateQueuedLibraryAsync("changed-before-use", 2);
        File.WriteAllText(library.NextEnhancementBatch()[0].SourcePath, "changed source");
        var result = await new CumulativeEnhancementRunner(library, new SuccessfulWorker()).RunNextBatchAsync();
        Assert.Equal(2, result.Attempted);
        Assert.Equal(1, result.Failed);
        Assert.Equal(1, result.Completed);
    }

    [Fact]
    public async Task ACrashFailsItsBatchAndTheNextBatchStillRuns()
    {
        using var library = await CreateQueuedLibraryAsync("crash", 2);
        var crashed = await new CumulativeEnhancementRunner(library,
            new SuccessfulWorker(processError: new InvalidOperationException("The worker stopped."))).RunNextBatchAsync(1);
        Assert.Equal("The worker stopped.", crashed.CrashError);
        Assert.False(crashed.StopRun);
        Assert.Equal((1, 0, 1), (crashed.Attempted, crashed.Completed, crashed.Failed));
        Assert.Equal((1, 1), (crashed.Queue.QueuedSourceCount, crashed.Queue.FailedSourceCount));

        var next = await new CumulativeEnhancementRunner(library, new SuccessfulWorker()).RunNextBatchAsync(1);
        Assert.Null(next.CrashError);
        Assert.Equal(1, next.Completed);
    }

    [Theory]
    [InlineData("There is not enough space on the disk.")]
    [InlineData("[Errno 28] No space left on device")]
    public async Task AFullDiskStopsTheRunAndKeepsTheQueue(string message)
    {
        using var library = await CreateQueuedLibraryAsync("full", 2);
        var result = await new CumulativeEnhancementRunner(library,
            new SuccessfulWorker(processError: new InvalidOperationException(message))).RunNextBatchAsync(2);
        Assert.True(result.StopRun);
        Assert.Equal(message, result.CrashError);
        Assert.Equal((2, 0), (result.Queue.QueuedSourceCount, result.Queue.FailedSourceCount));
    }

    [Fact]
    public async Task CancellationStillThrowsAndKeepsTheQueue()
    {
        using var library = await CreateQueuedLibraryAsync("cancel", 1);
        await Assert.ThrowsAsync<OperationCanceledException>(() => new CumulativeEnhancementRunner(library,
            new SuccessfulWorker(processError: new OperationCanceledException())).RunNextBatchAsync());
        Assert.Equal(1, library.PendingEnhancementQueue().QueuedSourceCount);
    }

    [Fact]
    public async Task AMissingGameFileFailsOnlyThatDat()
    {
        using var library = await CreateQueuedLibraryAsync("missing-file", 2);
        File.Delete(library.NextEnhancementBatch()[0].SourcePath);
        var result = await new CumulativeEnhancementRunner(library, new SuccessfulWorker()).RunNextBatchAsync();
        Assert.Equal((1, 1), (result.Completed, result.Failed));
        Assert.Null(result.CrashError);
    }

    [Fact]
    public async Task AGameWhoseFolderIsGoneIsNotQueuedButAnotherWithTheSameFileIs()
    {
        using var library = await CreateQueuedLibraryAsync("a-first", 1);
        library.DiscardPendingEnhancements();
        var first = Assert.Single(library.Locations());
        var second = library.RegisterLocation("Second", CreateGame("b-second", 1));
        await library.ReconcileLocationAsync(second.Id);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={library.DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO logical_location_path_membership(node_id,location_id,relative_path,policy_mode)
                SELECT DISTINCT m.node_id,l.id,m.relative_path,m.policy_mode
                FROM logical_location_path_membership m JOIN locations l WHERE true ON CONFLICT DO NOTHING;
                """;
            command.ExecuteNonQuery();
        }
        Directory.Delete(first.GameRoot, recursive: true);

        Assert.Equal(1, library.QueueSelectedEnhancements().QueuedSourceCount);
        Assert.Equal(second.Id, Assert.Single(library.NextEnhancementBatch()).LocationId);

        Directory.Delete(second.GameRoot, recursive: true);
        Assert.Equal(0, library.EnhancementQueuePreview().QueuedSourceCount);
    }

    private async Task<FederatedLibrary> CreateQueuedLibraryAsync(string name, int datCount)
    {
        var game = CreateGame(name, datCount);
        var catalogPath = Path.Combine(_root, $"{name}.json");
        var entries = Enumerable.Range(1, datCount).Select(file => new
        {
            relative_path = $"ROM/1/{file}.DAT",
            workflow_status = "analyzable",
            client_usage_status = "table-referenced",
            category = "zone-scenery",
            eligible_texture_count = 1,
        }).ToArray();
        File.WriteAllText(catalogPath, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = game,
            summary = new { texture_bearing_dat_files = datCount },
            entries,
            collections_schema_version = 1,
            collection_families = new[] { new { id = "world", label = "World areas" } },
            collections = new[]
            {
                new
                {
                    id = "region:test",
                    family = "world",
                    kind = "region",
                    label = "Test region",
                    diagnostic = false,
                    dat_count = datCount,
                    blocked_dat_count = 0,
                    texture_count = datCount,
                    eligible_texture_count = datCount,
                    dat_paths = entries.Select(entry => entry.relative_path).ToArray(),
                },
            },
        }));
        var library = new FederatedLibrary(Path.Combine(_root, $"{name}-library"));
        var location = library.RegisterLocation("Test game", game);
        await library.ReconcileLocationAsync(location.Id);
        library.ImportLogicalCatalog(DatCatalog.Load(catalogPath, game));
        library.SetLogicalSelection("region:test", true);
        Assert.Equal(datCount, library.QueueSelectedEnhancements().QueuedSourceCount);
        return library;
    }

    private string CreateGame(string name, int datCount)
    {
        var root = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(root, "ROM"));
        var ftable = new byte[datCount * 2];
        var vtable = Enumerable.Repeat((byte)1, datCount).ToArray();
        for (var index = 0; index < datCount; index++)
        {
            var file = index + 1;
            BinaryPrimitives.WriteUInt16LittleEndian(
                ftable.AsSpan(index * 2, 2),
                checked((ushort)((1 << 7) | file)));
            var dat = Path.Combine(root, "ROM", "1", $"{file}.DAT");
            Directory.CreateDirectory(Path.GetDirectoryName(dat)!);
            File.WriteAllBytes(dat, [(byte)file]);
        }
        File.WriteAllBytes(Path.Combine(root, "FTABLE.DAT"), ftable);
        File.WriteAllBytes(Path.Combine(root, "VTABLE.DAT"), vtable);
        return root;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
        GC.SuppressFinalize(this);
    }

    private sealed class SuccessfulWorker(string? invalidBuildPath = null, Exception? processError = null,
        string repair = "declined") : ICumulativeEnhancementWorker
    {
        public bool DirectProcessObserved { get; private set; }
        public bool DirectBuildObserved { get; private set; }
        public int ProcessInvocationCount { get; private set; }
        public int BuildInvocationCount { get; private set; }
        public int RepairRequestCount { get; private set; }

        public async Task<IReadOnlyList<BuildBatchWorkerResult>> RepairAlphaManyAsync(
            IReadOnlyList<AlphaRepairRequest> requests, string resultPath, string variant,
            IProgress<WorkerProgressEvent>? batchProgress = null, CancellationToken cancellationToken = default)
        {
            RepairRequestCount += requests.Count;
            Assert.All(requests, request => Assert.True(File.Exists(request.Saved.ObjectPath)));
            if (repair == "crashed") throw new InvalidOperationException("The worker stopped.");
            if (repair == "declined") return [];
            var builder = new SuccessfulWorker(repair == "invalid" ? requests[0].Manifest.SourceRelativePath : null);
            return await builder.BuildManyAsync(requests.Select(request => request.Manifest).ToArray(),
                resultPath, variant, directBuild: true);
        }

        public Task<IReadOnlyList<AnalysisBatchWorkerResult>> AnalyzeManyAsync(
            IReadOnlyList<JobManifest> manifests,
            string resultPath,
            IProgress<string>? progress = null,
            IProgress<WorkerProgressEvent>? batchProgress = null,
            CancellationToken cancellationToken = default)
        {
            var results = manifests.Select(manifest =>
            {
                var reportPath = Path.Combine(manifest.WorkspacePath, "artifacts", "analysis-report.json");
                File.WriteAllText(reportPath, JsonSerializer.Serialize(new
                {
                    analysis_succeeded = true,
                    source_hash_matches = true,
                    source_sha256_actual = manifest.SourceSha256,
                    counts = new { recognized_textures = 1, ignored_original = 0 },
                    policy_routing = new
                    {
                        profile_set_id = "ffxi-empirical-all-textures",
                        profile_set_version = 3,
                        profile_set_sha256 = SavedVariantTestEvidence.PolicyIdentity,
                        selection_policy = EnhancementPolicies.Default,
                        action_counts = new Dictionary<string, int> { ["enhance"] = 1 },
                    },
                    categories = new
                    {
                        eligible = Array.Empty<object>(),
                        @protected = Array.Empty<object>(),
                        unsupported_processing = Array.Empty<object>(),
                    },
                }));
                return new AnalysisBatchWorkerResult(
                    manifest, true, reportPath, "One texture is ready.", true, null);
            }).ToArray();
            return Task.FromResult<IReadOnlyList<AnalysisBatchWorkerResult>>(results);
        }

        public Task<IReadOnlyList<ProcessBatchWorkerResult>> ProcessManyAsync(
            IReadOnlyList<JobManifest> manifests,
            string resultPath,
            string variant,
            IProgress<string>? progress = null,
            IProgress<WorkerProgressEvent>? batchProgress = null,
            CancellationToken cancellationToken = default,
            string gpuWorkloadMode = GpuWorkloadModes.FullSpeed,
            string? gpuWorkloadControlPath = null,
            string? stopAfterCurrentDatControlPath = null,
            bool directBuild = false,
            EnhanceRecipes? enhanceRecipes = null)
        {
            ProcessInvocationCount++;
            if (processError is not null) throw processError;
            DirectProcessObserved = directBuild;
            Assert.True(directBuild);
            var results = manifests.Select(manifest =>
            {
                var processRoot = Path.Combine(manifest.WorkspacePath, "artifacts", "process");
                Directory.CreateDirectory(processRoot);
                var selectedOutput = Path.Combine(processRoot, "selected.bin");
                File.WriteAllBytes(selectedOutput, [1, 2, 3]);
                var processReportPath = Path.Combine(processRoot, "process-report.json");
                File.WriteAllText(processReportPath, JsonSerializer.Serialize(new ProcessReport
                {
                    Status = "completed",
                    SelectedVariant = variant,
                    RestorationRecipe = ProcessReport.RefinedFourXRecipe,
                    EligibleTextureCount = 1,
                    CompletedTextureCount = 1,
                    Textures =
                    [
                        new ProcessTexture
                        {
                            BlockIndex = 0,
                            TextureName = "test",
                            SelectedOutput = selectedOutput,
                            SelectedOutputSha256 = FileHash.Sha256(selectedOutput),
                            SelectedActualScale = 4,
                        },
                    ],
                }));
                return new ProcessBatchWorkerResult(
                    manifest, true, processReportPath, null, "Processed.", null, variant);
            }).ToArray();
            return Task.FromResult<IReadOnlyList<ProcessBatchWorkerResult>>(results);
        }

        public Task<IReadOnlyList<BuildBatchWorkerResult>> BuildManyAsync(
            IReadOnlyList<JobManifest> manifests,
            string resultPath,
            string variant,
            IProgress<string>? progress = null,
            IProgress<WorkerProgressEvent>? batchProgress = null,
            CancellationToken cancellationToken = default,
            bool directBuild = false)
        {
            BuildInvocationCount++;
            DirectBuildObserved = directBuild;
            Assert.True(directBuild);
            var results = manifests.Select(manifest =>
            {
                var buildRoot = Path.Combine(manifest.WorkspacePath, "artifacts", "build");
                var packRoot = Path.Combine(buildRoot, "pack");
                Directory.CreateDirectory(packRoot);
                var output = Path.Combine(packRoot, "output.DAT");
                File.WriteAllBytes(output, [4, 3, 2, 1]);
                var reportPath = Path.Combine(buildRoot, "build-report.json");
                var invalid = DatCatalog.NormalizeRelativePath(manifest.SourceRelativePath).Equals(
                    DatCatalog.NormalizeRelativePath(invalidBuildPath ?? string.Empty),
                    StringComparison.OrdinalIgnoreCase);
                File.WriteAllText(reportPath, JsonSerializer.Serialize(new BuildReport
                {
                    Status = "completed",
                    RestorationRecipe = ProcessReport.RefinedFourXRecipe,
                    AlphaRecipe = BuildReport.CurrentAlphaRecipe,
                    Variant = variant,
                    Scale = BuildVariants.RequestedScale(variant),
                    SourceSha256 = manifest.SourceSha256,
                    PolicyMode = EnhancementPolicies.Default,
                    PolicyProfileSha256 = SavedVariantTestEvidence.PolicyIdentity,
                    SourceSha256AfterBuild = manifest.SourceSha256,
                    SourceHashMatches = true,
                    SourceRelativePath = manifest.SourceRelativePath,
                    OutputDat = output,
                    OutputBytes = new FileInfo(output).Length,
                    OutputSha256 = invalid ? new string('0', 64) : FileHash.Sha256(output),
                    ValidationPassed = true,
                    Validation = new BuildValidation
                    {
                        UntouchedBlocksByteExact = true,
                        GateZeroBPassed = true,
                        AlphaExactAfterQuantization = true,
                        AllReplacementsSingleMip = true,
                    },
                }));
                return new BuildBatchWorkerResult(
                    manifest, true, reportPath, packRoot, variant, "Built.", null);
            }).ToArray();
            return Task.FromResult<IReadOnlyList<BuildBatchWorkerResult>>(results);
        }
    }
}
