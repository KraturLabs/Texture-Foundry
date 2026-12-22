using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FFXITextureLab.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class TexturePackTests : IDisposable
{
    private const string Default = EnhanceRecipes.DefaultIdentity;
    private const string SpanPair = "environment=builtin:pbrify-v4;everything-else=custom-span";
    private const string Env = TextureSetGroups.Environment;
    private const string Else = TextureSetGroups.EverythingElse;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "texture-packs-" + Guid.NewGuid().ToString("N"));
    private readonly FederatedLibrary _library;
    private readonly SqliteConnection _db;
    private readonly TextureSetLabels _labels;

    [Fact]
    public void FreshLibraryDefaultsToOrdinaryFourX()
    {
        Assert.Equal(BuildVariants.Enhanced4XSinglePass, _library.ActiveRecipe);
    }
    private int _entry;

    public TexturePackTests()
    {
        _library = new FederatedLibrary(_root);
        _db = new SqliteConnection($"Data Source={_library.DatabasePath};Pooling=False");
        _db.Open();
        Sql("INSERT INTO locations(id,display_name,game_root,enabled,table_fingerprint,updated_at_utc) VALUES('game','Game',$root,1,'known','2026-09-17T00:00:00.0000000+00:00');", ("$root", _root));
        Sql("INSERT INTO logical_nodes VALUES('family:environment',NULL,'family','World Areas','0');");
        Sql("INSERT INTO logical_nodes VALUES('region:bastok','family:environment','region','Bastok','0');");
        Sql("INSERT INTO logical_nodes VALUES('family:furniture-and-objects',NULL,'family','Furniture','1');");
        Sql("INSERT INTO logical_nodes VALUES('family:characters',NULL,'family','Characters','2');");
        Sql("INSERT INTO logical_nodes VALUES('race:galka','family:characters','race','Galka','0');");
        _labels = new TextureSetLabels(Path.Combine(_root, "no-registry"));
    }

    private static readonly (string Node, string Path)[] EnvironmentPaths =
        [("region:bastok", "ROM/1/35.DAT"), ("region:bastok", "ROM/1/36.DAT"), ("family:furniture-and-objects", "ROM/5/9.DAT")];
    private static readonly (string Node, string Path)[] CharacterPaths =
        [("race:galka", "ROM/56/111.DAT"), ("race:galka", "ROM/57/27.DAT")];

    [Fact]
    public async Task SetsUseGroupRecipeAndFullModelPairAndLabelsReadCleanly()
    {
        var env = Source("ROM/1/35.DAT", "region:bastok");
        var galka = Source("ROM/56/111.DAT", "race:galka");
        await Save(env, "ROM/1/35.DAT", BuildVariants.Standard4XSinglePass, Default);
        await Save(env, "ROM/1/35.DAT", BuildVariants.Standard4XSinglePass, Default); // later matching generation
        await Save(env, "ROM/1/35.DAT", BuildVariants.Standard4XSinglePass, SpanPair); // hidden opposite-side dependency
        await Save(galka, "ROM/56/111.DAT", BuildVariants.Standard4XSinglePass, Default);
        await Save(galka, "ROM/56/111.DAT", BuildVariants.Enhanced4X, SpanPair);
        await Save(galka, "ROM/56/111.DAT", BuildVariants.Standard2X, Default);
        await Save(galka, "ROM/56/111.DAT", BuildVariants.Enhanced3X, Default);
        // Historical rows without Library membership never become a Texture Set and are left alone.
        var orphan = Hash("orphan");
        Sql("INSERT INTO installation_inventory(location_id,relative_path,file_ids,exists_on_disk,sha256) VALUES('game','ROM/9/1.DAT','[]',1,$hash);", ("$hash", orphan));
        await Save(orphan, "ROM/9/1.DAT", BuildVariants.Standard4XSinglePass, Default);

        var sets = _library.ListTextureSets(_labels);
        Assert.Equal(6, sets.Count);
        var envDefault = Assert.Single(sets, s => s.Key == new TextureSetKey(Env, BuildVariants.Standard4XSinglePass, Default));
        Assert.Equal(2, envDefault.VariantCount);
        Assert.Equal("PBRify V4 · 4x · Standard Color (with HDCube3 + TextureDAT2)", envDefault.Label);
        var envSpan = Assert.Single(sets, s => s.Key == new TextureSetKey(Env, BuildVariants.Standard4XSinglePass, SpanPair));
        Assert.Equal("PBRify V4 · 4x · Standard Color (with custom-span)", envSpan.Label);
        Assert.Equal("Environment", envSpan.GroupName);
        Assert.Equal("HDCube3 + TextureDAT2 · 4x · Standard Color",
            Assert.Single(sets, s => s.Key == new TextureSetKey(Else, BuildVariants.Standard4XSinglePass, Default)).Label);
        Assert.Equal("custom-span · 4x Double · Enhanced Color",
            Assert.Single(sets, s => s.Key == new TextureSetKey(Else, BuildVariants.Enhanced4X, SpanPair)).Label);
        Assert.Equal("HDCube3 + TextureDAT2 · 2x · Standard Color",
            Assert.Single(sets, s => s.Key == new TextureSetKey(Else, BuildVariants.Standard2X, Default)).Label);
        Assert.Equal("HDCube3 + TextureDAT2 · 3x · Enhanced Color",
            Assert.Single(sets, s => s.Key == new TextureSetKey(Else, BuildVariants.Enhanced3X, Default)).Label);
        Assert.All(sets, s => Assert.Equal(0, s.UsedByPackCount));
        Assert.Equal(8L, Scalar("SELECT COUNT(*) FROM built_dat_variants"));
        Assert.Equal(envDefault.Key.Key, TextureSetKey.Require(envDefault.Key.Key).Key);
        Assert.Null(TextureSetKey.TryParse("nowhere|palette|x"));
    }

    [Fact]
    public async Task EnhanceRunsAutoCreatePartialAndCompletePacksWithoutDuplicates()
    {
        Assert.Null(_library.RecordTexturePackForRun(BuildVariants.Standard4XSinglePass, Default, _labels));
        var env = Source("ROM/1/35.DAT", "region:bastok");
        await Save(env, "ROM/1/35.DAT", BuildVariants.Standard4XSinglePass, Default);
        var envOnly = _library.RecordTexturePackForRun(BuildVariants.Standard4XSinglePass, Default, _labels)!;
        Assert.Equal(new TextureSetKey(Env, BuildVariants.Standard4XSinglePass, Default).Key, envOnly.EnvironmentSetKey);
        Assert.Null(envOnly.EverythingElseSetKey);
        Assert.Equal("Environment only · PBRify V4", envOnly.Name);
        Assert.Equal(envOnly.Id, _library.ActiveTexturePackId);

        // A later run adds Everything Else work: the old partial pack stays untouched, a complete pack appears.
        var galka = Source("ROM/56/111.DAT", "race:galka");
        await Save(galka, "ROM/56/111.DAT", BuildVariants.Standard4XSinglePass, Default);
        var complete = _library.RecordTexturePackForRun(BuildVariants.Standard4XSinglePass, Default, _labels)!;
        Assert.NotEqual(envOnly.Id, complete.Id);
        Assert.Equal("PBRify V4 / HDCube3 + TextureDAT2", complete.Name);
        Assert.Equal(complete.Id, _library.ActiveTexturePackId);
        Assert.Equal(2, _library.TexturePacks().Count);
        Assert.Contains(_library.TexturePacks(), p => p.Id == envOnly.Id && p.EverythingElseSetKey is null);

        _library.RenameTexturePack(complete.Id, "Main Pack");
        _library.ActivateTexturePack(envOnly.Id);
        var again = _library.RecordTexturePackForRun(BuildVariants.Standard4XSinglePass, Default, _labels)!;
        Assert.Equal(complete.Id, again.Id);
        Assert.Equal("Main Pack", again.Name);
        Assert.Equal(complete.Id, _library.ActiveTexturePackId);
        Assert.Equal(2, _library.TexturePacks().Count);

        // Everything-Else-only configuration.
        await Save(galka, "ROM/56/111.DAT", BuildVariants.Enhanced2X, SpanPair);
        var elseOnly = _library.RecordTexturePackForRun(BuildVariants.Enhanced2X, SpanPair, _labels)!;
        Assert.Null(elseOnly.EnvironmentSetKey);
        Assert.Equal("Everything Else only · custom-span", elseOnly.Name);
        Assert.Equal(3, _library.TexturePacks().Count);
        Assert.Equal(1, Assert.Single(_library.ListTextureSets(_labels), s => s.Key.RecipeId == BuildVariants.Enhanced2X).UsedByPackCount);
        Assert.Equal(2, Assert.Single(_library.ListTextureSets(_labels), s => s.Key.Group == Env).UsedByPackCount);
    }

    [Fact]
    public async Task ManualPacksRespectSlotsPairsAndActiveProtection()
    {
        var env = Source("ROM/1/35.DAT", "region:bastok");
        var galka = Source("ROM/56/111.DAT", "race:galka");
        await Save(env, "ROM/1/35.DAT", BuildVariants.Standard4XSinglePass, Default);
        await Save(galka, "ROM/56/111.DAT", BuildVariants.Standard4XSinglePass, Default);
        var envKey = new TextureSetKey(Env, BuildVariants.Standard4XSinglePass, Default).Key;
        var elseKey = new TextureSetKey(Else, BuildVariants.Standard4XSinglePass, Default).Key;

        Assert.Throws<ArgumentException>(() => _library.CreateTexturePack(null, null, labels: _labels));
        Assert.Throws<ArgumentException>(() => _library.CreateTexturePack(elseKey, null, labels: _labels));
        Assert.Throws<ArgumentException>(() => _library.CreateTexturePack(null, envKey, labels: _labels));
        Assert.Throws<InvalidOperationException>(() => _library.CreateTexturePack(
            new TextureSetKey(Env, BuildVariants.Standard2X, Default).Key, null, labels: _labels));

        var oneSided = _library.CreateTexturePack(envKey, null, labels: _labels);
        var complete = _library.CreateTexturePack(envKey, elseKey, labels: _labels);
        var elseSided = _library.CreateTexturePack(null, elseKey, labels: _labels);
        Assert.Throws<InvalidOperationException>(() => _library.CreateTexturePack(envKey, elseKey, labels: _labels));
        Assert.Equal(3, _library.TexturePacks().Count);
        Assert.Null(_library.ActiveTexturePackId);
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM enhancement_queue"));

        _library.ActivateTexturePack(complete.Id);
        var blocked = Assert.Throws<InvalidOperationException>(() => _library.DeleteTexturePack(complete.Id));
        Assert.Equal(FederatedLibrary.ActivePackDeleteMessage, blocked.Message);
        _library.DeleteTexturePack(oneSided.Id);
        Assert.Equal(2, _library.TexturePacks().Count);
        Assert.Equal(2, _library.ListTextureSets(_labels).Count);
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM built_dat_variants"));
        Assert.Equal(complete.Id, _library.ActiveTexturePackId);
        Assert.Throws<KeyNotFoundException>(() => _library.ActivateTexturePack("missing"));
        _library.ActivateTexturePack(elseSided.Id);
        _library.DeleteTexturePack(complete.Id);
    }

    [Fact]
    public async Task SizesCountDistinctObjectsAndDeletionReclaimsOnlyUnreferencedOnes()
    {
        var env = Source("ROM/1/35.DAT", "region:bastok");
        var env2 = Source("ROM/1/36.DAT", "region:bastok");
        var galka = Source("ROM/56/111.DAT", "race:galka");
        // Two variants in one set that share one physical object: counted once.
        var shared = await Save(env, "ROM/1/35.DAT", BuildVariants.Standard4XSinglePass, Default, content: "same bytes");
        var sharedAgain = await Save(env2, "ROM/1/36.DAT", BuildVariants.Standard4XSinglePass, Default, content: "same bytes");
        var own = await Save(env, "ROM/1/35.DAT", BuildVariants.Standard4XSinglePass, Default, content: "environment only bytes");
        // Another set (different pair) that reuses the shared object: it must survive deletion.
        await Save(env2, "ROM/1/36.DAT", BuildVariants.Standard4XSinglePass, SpanPair, content: "same bytes");
        await Save(galka, "ROM/56/111.DAT", BuildVariants.Standard4XSinglePass, Default, content: "galka bytes");
        var envKey = new TextureSetKey(Env, BuildVariants.Standard4XSinglePass, Default);
        var spanKey = new TextureSetKey(Env, BuildVariants.Standard4XSinglePass, SpanPair);
        var elseKey = new TextureSetKey(Else, BuildVariants.Standard4XSinglePass, Default);

        var sets = _library.ListTextureSets(_labels);
        var envSet = Assert.Single(sets, s => s.Key == envKey);
        Assert.Equal(3, envSet.VariantCount);
        Assert.Equal(ObjectBytes("same bytes") + ObjectBytes("environment only bytes"), envSet.StoredBytes);
        Assert.Equal(ObjectBytes("same bytes"), Assert.Single(sets, s => s.Key == spanKey).StoredBytes);

        var main = _library.CreateTexturePack(envKey.Key, elseKey.Key, "Main Pack", _labels);
        var spanTest = _library.CreateTexturePack(spanKey.Key, elseKey.Key, "SPAN Test", _labels);
        var elseOnly = _library.CreateTexturePack(null, elseKey.Key, "Else only", _labels);
        _library.ActivateTexturePack(main.Id);

        var blockedPlan = _library.PlanTextureSetDeletion([envKey]);
        Assert.True(blockedPlan.BlockedByActivePack);
        var blocked = Assert.Throws<InvalidOperationException>(() => _library.DeleteTextureSets([envKey]));
        Assert.Equal(FederatedLibrary.ActivePackSetDeleteMessage, blocked.Message);
        Assert.Equal(5L, Scalar("SELECT COUNT(*) FROM built_dat_variants"));
        Assert.Equal(3, _library.TexturePacks().Count);

        _library.ActivateTexturePack(elseOnly.Id);
        var plan = _library.PlanTextureSetDeletion([envKey]);
        Assert.False(plan.BlockedByActivePack);
        Assert.Equal(3, plan.VariantCount);
        Assert.Equal(new[] { "Main Pack" }, plan.PacksToDelete.Select(p => p.Name));
        // Only the environment-only output and the removed variants' reports become unreferenced.
        var reports = ReportBytes(shared, sharedAgain, own);
        Assert.Equal(ObjectBytes("environment only bytes") + reports, plan.ReclaimableBytes);

        var sharedObjectPath = ObjectPath(shared);
        var ownObjectPath = ObjectPath(own);
        var summary = _library.DeleteTextureSets([envKey]);
        Assert.Equal(3, summary.VariantsDeleted);
        Assert.Equal(1, summary.PacksDeleted);
        Assert.Equal(4, summary.ObjectsDeleted);
        Assert.Equal(plan.ReclaimableBytes, summary.BytesReclaimed);
        Assert.True(File.Exists(sharedObjectPath));
        Assert.False(File.Exists(ownObjectPath));
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM built_dat_variants"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM preferred_built_variants WHERE variant_key NOT IN (SELECT variant_key FROM built_dat_variants)"));
        var remaining = _library.ListTextureSets(_labels);
        Assert.Equal(2, remaining.Count);
        Assert.Contains(remaining, s => s.Key == spanKey);
        Assert.Contains(remaining, s => s.Key == elseKey);
        Assert.Equal(new[] { "SPAN Test", "Else only" }, _library.TexturePacks().Select(p => p.Name));
        Assert.Equal(elseOnly.Id, _library.ActiveTexturePackId);

        // Bulk deletion of the rest reclaims everything and removes every referencing pack.
        _library.ActivateTexturePack(spanTest.Id);
        _library.DeleteTexturePack(elseOnly.Id);
        _library.CreateTexturePack(null, elseKey.Key, "Else again", _labels);
        var bulk = _library.PlanTextureSetDeletion([elseKey]);
        Assert.Equal(new[] { "SPAN Test", "Else again" }, bulk.PacksToDelete.Select(p => p.Name));
        Assert.True(bulk.BlockedByActivePack);
        _library.ActivateTexturePack(_library.TexturePacks().Single(p => p.Name == "Else again").Id);
        Assert.False(_library.PlanTextureSetDeletion([spanKey]).BlockedByActivePack);
        _library.DeleteTextureSets([spanKey]);
        Assert.False(File.Exists(sharedObjectPath));
        Assert.Equal(new[] { "Else again" }, _library.TexturePacks().Select(p => p.Name));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM built_dat_variants"));
    }

    [Fact]
    public async Task NormalMapsCoverWhatEnabledGamesStage()
    {
        var env = Source("ROM/1/35.DAT", "region:bastok");
        var envDefault = await Save(env, "ROM/1/35.DAT", BuildVariants.Standard4XSinglePass, Default, active: true);

        Assert.False(_library.NormalMapsEnabled);
        _library.NormalMapsEnabled = true;
        Assert.True(_library.NormalMapsEnabled);
        var source = Assert.Single(_library.NormalMapSources());
        Assert.Equal("ROM/1/35.DAT", source.RelativePath);
        Assert.Equal(Object(envDefault), source.Sha256);
        Assert.True(File.Exists(source.Path));
        Assert.EndsWith("/Texture Foundry", source.View);

        // An added folder of DATs gets its own view, laid out like the game's folders.
        var folder = Path.Combine(_root, "NextHD");
        Directory.CreateDirectory(Path.Combine(folder, "ROM", "1"));
        File.WriteAllText(Path.Combine(folder, "ROM", "1", "40.DAT"), "dat");
        _library.NormalMapFolders = [folder];
        var added = Assert.Single(_library.NormalMapSources(), item => item.View == "NextHD");
        Assert.Equal("ROM/1/40.DAT", added.RelativePath);
        Assert.Null(added.Sha256);

        _library.SetLocationEnabled("game", false);
        Assert.Equal("NextHD", Assert.Single(_library.NormalMapSources()).View);
        Assert.True(_library.NormalMapsIncludeOverlays);
        Assert.False(_library.NormalMapsIncludeOriginals);
        Assert.EndsWith(FederatedLibrary.NormalMapViewFolderName, _library.NormalMapViewRoot);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void AnAddedRomFolderKeepsItsDatPathsAndOneProtectedSubfolderCostsOnlyItself()
    {
        Assert.False(_library.HasImportedMaps);
        var rom = Path.Combine(_root, "Mine", "ROM");
        var closed = Path.Combine(rom, "2");
        Directory.CreateDirectory(Path.Combine(rom, "1"));
        Directory.CreateDirectory(closed);
        File.WriteAllText(Path.Combine(rom, "1", "40.DAT"), "dat");
        var gone = Path.Combine(_root, "unplugged");
        _library.NormalMapFolders = [rom, gone];
        Assert.Equal([gone], _library.MissingNormalMapFolders());

        var folder = new DirectoryInfo(closed);
        var deny = new System.Security.AccessControl.FileSystemAccessRule(
            new System.Security.Principal.SecurityIdentifier("S-1-1-0"),
            System.Security.AccessControl.FileSystemRights.ListDirectory,
            System.Security.AccessControl.AccessControlType.Deny);
        var access = folder.GetAccessControl();
        access.AddAccessRule(deny);
        folder.SetAccessControl(access);
        try
        {
            // (an elevated Git Bash ignores the rule, so there this only checks the path)
            Assert.Equal("ROM/1/40.DAT", Assert.Single(_library.NormalMapSources()).RelativePath);
        }
        finally
        {
            access.RemoveAccessRule(deny);
            folder.SetAccessControl(access);
        }
    }

    [Fact]
    public async Task TheTextureCheckNamesEveryDamagedFile()
    {
        foreach (var name in new[] { "ROM/1/35.DAT", "ROM/1/36.DAT", "ROM/1/37.DAT" })
        {
            var key = await Save(Source(name, "region:bastok"), name, BuildVariants.Standard4XSinglePass, Default, active: true);
            var path = Path.Combine(_library.ObjectRoot, Object(key)[..2], Object(key));
            if (name.EndsWith("36.DAT")) File.WriteAllText(path, "damaged");
            if (name.EndsWith("37.DAT")) File.Delete(path);
        }

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => _library.DeepVerifyLibraryObjectsAsync());

        Assert.Contains("ROM/1/36.DAT (4x / Standard Color)", error.Message);
        Assert.Contains("ROM/1/37.DAT (4x / Standard Color)", error.Message);
        Assert.DoesNotContain("ROM/1/35.DAT", error.Message);
    }

    [Fact]
    public void AMissingOrDamagedLibraryFileIsExplainedAndNeverReplacedByAnEmptyOne()
    {
        var root = Path.Combine(_root, "lost");
        new FederatedLibrary(root).Dispose();
        var database = Path.Combine(root, "library.sqlite3");
        Directory.CreateDirectory(Path.Combine(root, "objects", "ab"));
        File.WriteAllText(Path.Combine(root, "objects", "ab", "texture"), "saved");

        File.WriteAllText(database, new string('x', 8192));
        var damaged = Assert.ThrowsAny<Exception>(() => new FederatedLibrary(root));
        Assert.Contains("is damaged", LibraryDatabaseErrors.FriendlyMessage(damaged));

        File.WriteAllText(database, "");
        Assert.Throws<InvalidDataException>(() => new FederatedLibrary(root));
        File.Delete(database);
        Assert.Contains("missing or empty", Assert.Throws<InvalidDataException>(() => new FederatedLibrary(root)).Message);
        Assert.False(File.Exists(database));
    }

    [Fact]
    public async Task ActivePackDecidesStagingCandidatesPerGroup()
    {
        var env = Source("ROM/1/35.DAT", "region:bastok");
        var furniture = Source("ROM/5/9.DAT", "family:furniture-and-objects");
        var galka = Source("ROM/56/111.DAT", "race:galka");
        var hands = Source("ROM/57/27.DAT", "race:galka");
        var envDefault = await Save(env, "ROM/1/35.DAT", BuildVariants.Standard4XSinglePass, Default, active: true);
        var furnitureDefault = await Save(furniture, "ROM/5/9.DAT", BuildVariants.Standard4XSinglePass, Default, active: true);
        var galkaDefault = await Save(galka, "ROM/56/111.DAT", BuildVariants.Standard4XSinglePass, Default, active: true);
        var galkaSpan = await Save(galka, "ROM/56/111.DAT", BuildVariants.Standard4XSinglePass, SpanPair);
        var handsSpan = await Save(hands, "ROM/57/27.DAT", BuildVariants.Standard4XSinglePass, SpanPair);
        var envKey = new TextureSetKey(Env, BuildVariants.Standard4XSinglePass, Default).Key;
        var elseDefaultKey = new TextureSetKey(Else, BuildVariants.Standard4XSinglePass, Default).Key;
        var elseSpanKey = new TextureSetKey(Else, BuildVariants.Standard4XSinglePass, SpanPair).Key;

        // No active pack: the historical per-source pointers still decide.
        Assert.Equal(_library.ImportedPackCandidates("game"), _library.StagingCandidates("game"));
        Assert.Equal(3, _library.StagingCandidates("game").Count);

        var complete = _library.CreateTexturePack(envKey, elseSpanKey, labels: _labels);
        _library.ActivateTexturePack(complete.Id);
        var staged = _library.StagingCandidates("game").ToDictionary(c => c.RelativePath, c => c.ObjectSha256);
        Assert.Equal(4, staged.Count);
        Assert.Equal(Object(envDefault), staged["ROM/1/35.DAT"]);
        Assert.Equal(Object(furnitureDefault), staged["ROM/5/9.DAT"]);
        Assert.Equal(Object(galkaSpan), staged["ROM/56/111.DAT"]);
        Assert.Equal(Object(handsSpan), staged["ROM/57/27.DAT"]);

        var envOnly = _library.CreateTexturePack(envKey, null, labels: _labels);
        _library.ActivateTexturePack(envOnly.Id);
        Assert.Equal(new[] { "ROM/1/35.DAT", "ROM/5/9.DAT" }, _library.StagingCandidates("game").Select(c => c.RelativePath));

        var elseOnly = _library.CreateTexturePack(null, elseDefaultKey, labels: _labels);
        _library.ActivateTexturePack(elseOnly.Id);
        var elseStaged = Assert.Single(_library.StagingCandidates("game"));
        Assert.Equal("ROM/56/111.DAT", elseStaged.RelativePath);
        Assert.Equal(Object(galkaDefault), elseStaged.ObjectSha256);

        // Switching packs changes the desired view, so the shared materialization path rebuilds it.
        var first = await _library.MaterializeLocationPackViewAsync("game", _library.StagingCandidates("game"));
        Assert.True(_library.CurrentLocationPackMatchesCandidates("game", _library.StagingCandidates("game")));
        _library.ActivateTexturePack(complete.Id);
        Assert.False(_library.CurrentLocationPackMatchesCandidates("game", _library.StagingCandidates("game")));
        var second = await _library.MaterializeLocationPackViewAsync("game", _library.StagingCandidates("game"));
        Assert.NotEqual(first.GenerationId, second.GenerationId);
        Assert.Equal(4, second.SharedPathCount + second.DeltaPathCount);
        Assert.True(_library.CurrentLocationPackMatchesCandidates("game", _library.StagingCandidates("game")));
    }

    [Fact]
    public async Task OneRunPackStagesBothGroups()
    {
        // One Enhance run records both sides with the same recipe pair; each group must still stage.
        var env = Source("ROM/1/35.DAT", "region:bastok");
        var galka = Source("ROM/56/111.DAT", "race:galka");
        var envVariant = await Save(env, "ROM/1/35.DAT", BuildVariants.Standard4XSinglePass, Default);
        var galkaVariant = await Save(galka, "ROM/56/111.DAT", BuildVariants.Standard4XSinglePass, Default);
        var pack = _library.RecordTexturePackForRun(BuildVariants.Standard4XSinglePass, Default, _labels)!;
        Assert.NotNull(pack.EnvironmentSetKey);
        Assert.NotNull(pack.EverythingElseSetKey);

        var staged = _library.StagingCandidates("game").ToDictionary(c => c.RelativePath, c => c.ObjectSha256);
        Assert.Equal(2, staged.Count);
        Assert.Equal(Object(envVariant), staged["ROM/1/35.DAT"]);
        Assert.Equal(Object(galkaVariant), staged["ROM/56/111.DAT"]);
    }

    [Fact]
    public async Task ManualActivationPinsTheChoiceAgainstAutomaticEnhanceActivation()
    {
        var env = Source("ROM/1/35.DAT", "region:bastok");
        var galka = Source("ROM/56/111.DAT", "race:galka");
        await Save(env, "ROM/1/35.DAT", BuildVariants.Standard4XSinglePass, Default);
        // First normal Enhance: no explicit choice exists, so the resulting pack activates itself.
        var packA = _library.RecordTexturePackForRun(BuildVariants.Standard4XSinglePass, Default, _labels)!;
        Assert.Equal(packA.Id, _library.ActiveTexturePackId);
        Assert.False(_library.ActiveTexturePackIsPinned);

        await Save(galka, "ROM/56/111.DAT", BuildVariants.Standard2X, SpanPair);
        var packB = _library.RecordTexturePackForRun(BuildVariants.Standard2X, SpanPair, _labels)!;
        Assert.Equal(packB.Id, _library.ActiveTexturePackId);

        // The user picks Pack A from Packs: later runs create/reuse packs but leave A active.
        _library.ActivateTexturePack(packA.Id, explicitChoice: true);
        Assert.True(_library.ActiveTexturePackIsPinned);
        await Save(galka, "ROM/56/111.DAT", BuildVariants.Enhanced3X, Default);
        var packC = _library.RecordTexturePackForRun(BuildVariants.Enhanced3X, Default, _labels)!;
        Assert.Equal(3, _library.TexturePacks().Count);
        Assert.Equal(packA.Id, _library.ActiveTexturePackId);
        Assert.Equal(packB.Id, _library.RecordTexturePackForRun(BuildVariants.Standard2X, SpanPair, _labels)!.Id);
        Assert.Equal(packA.Id, _library.ActiveTexturePackId);
        Assert.Equal(new[] { "ROM/1/35.DAT" }, _library.StagingCandidates("game").Select(c => c.RelativePath));

        // Manually activating another pack moves the pinned choice.
        _library.ActivateTexturePack(packC.Id, explicitChoice: true);
        Assert.Equal(packC.Id, _library.ActiveTexturePackId);
        Assert.True(_library.ActiveTexturePackIsPinned);
        Assert.Equal(new[] { "ROM/56/111.DAT" }, _library.StagingCandidates("game").Select(c => c.RelativePath));
        _library.RecordTexturePackForRun(BuildVariants.Standard4XSinglePass, Default, _labels);
        Assert.Equal(packC.Id, _library.ActiveTexturePackId);
    }

    [Fact]
    public void CompactTagsAreConsistentAcrossDetailAndColor()
    {
        Assert.Equal("2×", TextureSetLabels.DetailTag(BuildVariants.Standard2X));
        Assert.Equal("3×", TextureSetLabels.DetailTag(BuildVariants.Enhanced3X));
        Assert.Equal("4×", TextureSetLabels.DetailTag(BuildVariants.Standard4XSinglePass));
        Assert.Equal("4×D", TextureSetLabels.DetailTag(BuildVariants.Enhanced4X));
        Assert.Equal("Std", TextureSetLabels.ColorTag(BuildVariants.Standard4X));
        Assert.Equal("Enh", TextureSetLabels.ColorTag(BuildVariants.Enhanced2X));
        var keys = new[]
        {
            new TextureSetKey(Env, BuildVariants.Standard4XSinglePass, Default),
            new TextureSetKey(Env, BuildVariants.Standard4XSinglePass, SpanPair),
            new TextureSetKey(Else, BuildVariants.Enhanced4X, Default),
        };
        var recipes = _labels.RecipeLabels(keys);
        Assert.Equal("PBRify V4 (with HDCube3 + TextureDAT2)", recipes[keys[0]]);
        Assert.Equal("PBRify V4 (with custom-span)", recipes[keys[1]]);
        Assert.Equal("HDCube3 + TextureDAT2", recipes[keys[2]]);
    }

    [Fact]
    public async Task APackUsesTheRepairedBuildAndNotTheOlderOneBesideIt()
    {
        // GitHub #13. Keys are hashes, so several files make sure some older builds have the lower key.
        var expected = new Dictionary<string, string>();
        var olderIsLower = 0;
        for (var file = 1; file <= 12; file++)
        {
            var path = $"ROM/1/{file}.DAT";
            var source = Source(path, "region:bastok");
            var older = await Save(source, path, BuildVariants.Standard4XSinglePass, Default, alphaRecipe: null);
            var repaired = await Save(source, path, BuildVariants.Standard4XSinglePass, Default);
            if (string.CompareOrdinal(older, repaired) < 0) olderIsLower++;
            expected[path] = Object(repaired);
        }
        Assert.InRange(olderIsLower, 1, 12);
        _library.RecordTexturePackForRun(BuildVariants.Standard4XSinglePass, Default, _labels);
        Assert.Equal(expected, _library.StagingCandidates("game").ToDictionary(c => c.RelativePath, c => c.ObjectSha256));
    }

    [Fact]
    public async Task ResetClearsPackRecords()
    {
        var env = Source("ROM/1/35.DAT", "region:bastok");
        await Save(env, "ROM/1/35.DAT", BuildVariants.Standard4XSinglePass, Default);
        _library.RecordTexturePackForRun(BuildVariants.Standard4XSinglePass, Default, _labels);
        Assert.Single(_library.TexturePacks());
        var projectRoot = Path.Combine(_root, "project");
        Directory.CreateDirectory(Path.Combine(projectRoot, "work"));
        using var managed = new FederatedLibrary(FederatedLibrary.DefaultRoot(projectRoot));
        Sql(managed, "INSERT OR REPLACE INTO library_settings VALUES('texture_packs','{\"schemaVersion\":1,\"packs\":[{\"id\":\"a\",\"name\":\"A\",\"environmentSetKey\":\"environment|palette-4x-single|x\",\"everythingElseSetKey\":null}]}','now');");
        Sql(managed, "INSERT OR REPLACE INTO library_settings VALUES('active_texture_pack','a','now');");
        Sql(managed, "INSERT OR REPLACE INTO library_settings VALUES('active_texture_pack_pinned','1','now');");
        Assert.Single(managed.TexturePacks());
        Assert.True(managed.ActiveTexturePackIsPinned);
        managed.ResetAllGeneratedTextures(projectRoot);
        Assert.Empty(managed.TexturePacks());
        Assert.Null(managed.ActiveTexturePackId);
        Assert.False(managed.ActiveTexturePackIsPinned);
    }

    private string Source(string path, string node)
    {
        var hash = Hash("source " + path);
        var sourcePath = Path.Combine(_root, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        File.WriteAllText(sourcePath, "source " + path);
        Sql("INSERT INTO installation_inventory(location_id,relative_path,file_ids,exists_on_disk,sha256) VALUES('game',$path,'[]',1,$hash);", ("$path", path), ("$hash", hash));
        Sql("INSERT INTO logical_location_path_membership VALUES($node,'game',$path,'default');", ("$node", node), ("$path", path));
        return hash;
    }

    private async Task<string> Save(string source, string path, string recipe, string? modelRecipeId,
        bool active = false, string? content = null,
        string? alphaRecipe = BuildReport.CurrentAlphaRecipe)
    {
        var entry = (++_entry).ToString();
        var outputPath = Path.Combine(_root, "output-" + entry);
        File.WriteAllText(outputPath, content ?? "output " + entry);
        var output = await _library.PutObjectAsync(outputPath);
        var reportPath = Path.Combine(_root, "report-" + entry);
        File.WriteAllText(reportPath, JsonSerializer.Serialize(new BuildReport
        {
            PolicyMode = "default", PolicyProfileSha256 = SavedVariantTestEvidence.PolicyIdentity,
            RestorationRecipe = ProcessReport.RefinedFourXRecipe, AlphaRecipe = alphaRecipe, ModelRecipeId = modelRecipeId,
            Status = "completed", Variant = recipe, Scale = BuildVariants.RequestedScale(recipe),
            SourceSha256 = source, SourceSha256AfterBuild = source, SourceHashMatches = true, SourceRelativePath = path,
            OutputDat = "Z:/gone/output.dat", OutputSha256 = output.Sha256, OutputBytes = output.ByteCount,
            ValidationPassed = true, Validation = new BuildValidation { UntouchedBlocksByteExact = true,
                GateZeroBPassed = true, AlphaExactAfterQuantization = true, AllReplacementsSingleMip = true },
        }));
        var report = await _library.PutObjectAsync(reportPath);
        var provenance = JsonSerializer.Serialize(new { source = "cumulative-enhance", entryId = entry,
            sourceDatSha256 = source, outputSha256 = output.Sha256, reportSha256 = report.Sha256,
            recipeId = recipe, restorationRecipe = ProcessReport.RefinedFourXRecipe, alphaRecipe, modelRecipeId, policyMode = "default",
            policyProfileSha256 = SavedVariantTestEvidence.PolicyIdentity,
            compatibilityEvidence = VariantCompatibilityEvidence.FromReport(
                JsonSerializer.Deserialize<BuildReport>(File.ReadAllText(report.Path))!, report.Sha256) },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var key = Hash(provenance);
        Sql("INSERT INTO built_dat_variants VALUES($key,$source,$json,$output,1);", ("$key", key), ("$source", source), ("$json", provenance), ("$output", output.Sha256));
        if (active) Sql("INSERT OR REPLACE INTO active_built_recipes VALUES($source,$recipe,'default',$key); INSERT OR REPLACE INTO preferred_built_variants VALUES($source,$key);", ("$source", source), ("$recipe", recipe), ("$key", key));
        return key;
    }

    private string Object(string variantKey)
    {
        using var command = _db.CreateCommand();
        command.CommandText = "SELECT object_sha256 FROM built_dat_variants WHERE variant_key=$key";
        command.Parameters.AddWithValue("$key", variantKey);
        return (string)command.ExecuteScalar()!;
    }

    private string ObjectPath(string variantKey)
    {
        var sha = Object(variantKey);
        return Path.Combine(_library.ObjectRoot, sha[..2], sha);
    }

    private static long ObjectBytes(string content) => Encoding.UTF8.GetByteCount(content);

    private long ReportBytes(params string[] variantKeys)
    {
        long sum = 0;
        foreach (var key in variantKeys)
        {
            using var command = _db.CreateCommand();
            command.CommandText = """
                SELECT o.byte_count FROM built_dat_variants v
                JOIN verified_objects o ON o.object_sha256=json_extract(v.provenance_json,'$.reportSha256')
                WHERE v.variant_key=$key;
                """;
            command.Parameters.AddWithValue("$key", key);
            sum += Convert.ToInt64(command.ExecuteScalar());
        }
        return sum;
    }

    private void Sql(string sql, params (string Name, object Value)[] values) => Sql(_db, sql, values);

    private static void Sql(FederatedLibrary library, string sql)
    {
        using var db = new SqliteConnection($"Data Source={library.DatabasePath};Pooling=False");
        db.Open();
        Sql(db, sql);
    }

    private static void Sql(SqliteConnection db, string sql, params (string Name, object Value)[] values)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    private long Scalar(string sql, params (string Name, object Value)[] values)
    {
        using var command = _db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    public void Dispose()
    {
        _db.Dispose();
        _library.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }
}
