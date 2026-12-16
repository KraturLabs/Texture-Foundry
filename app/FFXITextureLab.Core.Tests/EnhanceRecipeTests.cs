using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

/// <summary>Durable coverage for the persistent Enhance model recipes: identity, persistence in the
/// settings file, removal guidance and the Models "Use for Enhance" layout contract.</summary>
public class EnhanceRecipeTests
{
    [Fact]
    public void EnhanceRecipesDefaultIdentityMatchesWorkerAndRoundTrips()
    {
        var recipes = EnhanceRecipes.Default;
        Assert.Equal("environment=builtin:pbrify-v4;everything-else=builtin:hdcube3+builtin:texturedat2", recipes.Identity);
        Assert.True(recipes.IsDefault);
        Assert.False(recipes.UsesCustomModels);
        Assert.Equal(new ModelRecipe("builtin:pbrify-v4"), recipes.Environment);
        Assert.Equal(new ModelRecipe("builtin:hdcube3", "builtin:texturedat2"), recipes.EverythingElse);
        Assert.Equal(recipes, EnhanceRecipes.FromJson(recipes.ToJson()));
        Assert.Equal("""{"environment":{"primary":"builtin:pbrify-v4","blend_with":null},"everything_else":{"primary":"builtin:hdcube3","blend_with":"builtin:texturedat2"}}""",
            recipes.ToJson().ToJsonString());
        var custom = new EnhanceRecipes(new ModelRecipe("builtin:pbrify-v4", "builtin:hdcube3"), new ModelRecipe("custom-abc"));
        Assert.False(custom.IsDefault);
        Assert.True(custom.UsesCustomModels);
        Assert.Equal("environment=builtin:pbrify-v4+builtin:hdcube3;everything-else=custom-abc", custom.Identity);
        Assert.Equal(custom, EnhanceRecipes.FromJson(System.Text.Json.Nodes.JsonNode.Parse(custom.ToJson().ToJsonString())));
        // Blend order matters: the midpoint is Primary-then-Blend, so swapping slots is a different identity.
        Assert.NotEqual(custom.Identity, new EnhanceRecipes(new ModelRecipe("builtin:hdcube3", "builtin:pbrify-v4"), new ModelRecipe("custom-abc")).Identity);
        Assert.Equal("Everything Else", custom.RecipeUsing("custom-abc"));
        Assert.Equal("Environment", custom.RecipeUsing("builtin:hdcube3"));
        Assert.Null(custom.RecipeUsing("custom-other"));
        Assert.Equal("This model is currently used by the Environment recipe.", EnhanceRecipes.RemovalBlockedMessage("Environment"));
        // Unreadable stored values fall back to Default in memory; nothing is rewritten.
        foreach (var json in new[] { "null", "[]", "{}", """{"environment":{"primary":"a","blend_with":"a"},"everything_else":{"primary":"b"}}""",
                     """{"environment":{"blend_with":"a"},"everything_else":{"primary":"b"}}""" })
            Assert.Equal(EnhanceRecipes.Default, EnhanceRecipes.FromJson(System.Text.Json.Nodes.JsonNode.Parse(json)));
    }

    [Fact]
    public void EnhanceRecipesPersistAndSurviveRestartUnderCuda()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var settings = new ProcessingEngineSettings(root);
            Assert.Equal("auto", settings.SessionBackend);
            Assert.Equal(EnhanceRecipes.Default, settings.ReadEnhanceRecipes());
            var custom = new EnhanceRecipes(new ModelRecipe("builtin:texturedat2"), new ModelRecipe("custom-abc", "builtin:hdcube3"));
            settings.SaveEnhanceRecipes(custom);
            Assert.Equal(custom, settings.ReadEnhanceRecipes());
            // The saved recipes are what Enhance runs; nothing substitutes Default because of an engine.
            var restarted = new ProcessingEngineSettings(root);
            Assert.Equal("auto", restarted.SessionBackend);
            Assert.Equal(custom, restarted.ReadEnhanceRecipes());
            Assert.True(custom.UsesCustomModels);
            restarted.SaveEnhanceRecipes(EnhanceRecipes.Default);
            Assert.True(new ProcessingEngineSettings(root).ReadEnhanceRecipes().IsDefault);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("\0\0\0")]
    [InlineData("")]
    [InlineData("{\"backend\": ")]
    [InlineData("[]")]
    public void DamagedSettingsAreSetAsideAndDefaultsUsed(string damaged)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var path = Path.Combine(root, "config", "inference.local.json");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, damaged);
            // A file another program holds open isn't damaged: it stays, and the error says so.
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Throws<IOException>(() => new ProcessingEngineSettings(root));
            Assert.True(File.Exists(path));

            Assert.Equal("auto", new ProcessingEngineSettings(root).SessionBackend);
            Assert.False(File.Exists(path));
            Assert.Equal(damaged, File.ReadAllText(path + ".broken"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void UseForEnhanceSectionSitsBelowCompareModelsWithoutConnectorsOrContinue()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "FFXITextureLab.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var xaml = File.ReadAllText(Path.Combine(directory!.FullName, "app", "FFXITextureLab", "LibraryWindow.xaml"));
        var modelsStart = xaml.IndexOf("x:Name=\"ModelsPage\"", StringComparison.Ordinal);
        var modelsEnd = xaml.IndexOf("x:Name=\"OptionsPage\"", modelsStart, StringComparison.Ordinal);
        var models = xaml[modelsStart..modelsEnd];
        Assert.Equal(1, Count(models, "<ColumnDefinition Width=\"240\"/>"));
        Assert.Equal(2, Count(models, "<Grid Width=\"752\" HorizontalAlignment=\"Center\""));
        foreach (var name in new[] { "EnvironmentPrimaryCombo", "EnvironmentBlendCombo", "EverythingElsePrimaryCombo",
                     "EverythingElseBlendCombo", "RestoreEnhanceDefaultsButton", "EnhanceRecipeStatusText" })
            Assert.Contains($"x:Name=\"{name}\"", models, StringComparison.Ordinal);
        Assert.Contains("Use for Enhance", models, StringComparison.Ordinal);
        Assert.Contains("Choose the model recipes Texture Foundry will use for future Enhance runs.", models, StringComparison.Ordinal);
        Assert.Contains("Content=\"Restore defaults\"", models, StringComparison.Ordinal);
        Assert.DoesNotContain("Continue", models, StringComparison.Ordinal);
        Assert.True(models.IndexOf("Compare Models", StringComparison.Ordinal) < models.IndexOf("Use for Enhance", StringComparison.Ordinal));
        // The assignment area has no connector strokes of its own.
        var enhanceSection = models[models.IndexOf("Use for Enhance", StringComparison.Ordinal)..];
        Assert.DoesNotContain("Branch", enhanceSection, StringComparison.Ordinal);
        Assert.DoesNotContain("Height=\"2\" ", enhanceSection, StringComparison.Ordinal);
    }

    private static int Count(string value, string fragment) =>
        (value.Length - value.Replace(fragment, "", StringComparison.Ordinal).Length) / fragment.Length;
}
