using System.Text.Json.Nodes;

namespace FFXITextureLab.Core;

/// <summary>The persistent production model assignment: one recipe per existing treatment group.
/// Environment covers textures routed to PBRify today; Everything Else covers the 50/50 group.</summary>
public sealed record EnhanceRecipes(ModelRecipe Environment, ModelRecipe EverythingElse)
{
    public const string EnvironmentName = "Environment";
    public const string EverythingElseName = "Everything Else";
    public static readonly EnhanceRecipes Default = new(
        new ModelRecipe("builtin:pbrify-v4"), new ModelRecipe("builtin:hdcube3", "builtin:texturedat2"));
    /// <summary>Saved Library output recorded before recipes existed is exactly this configuration.</summary>
    public const string DefaultIdentity = "environment=builtin:pbrify-v4;everything-else=builtin:hdcube3+builtin:texturedat2";

    public string Identity => $"environment={Text(Environment)};everything-else={Text(EverythingElse)}";
    public bool IsDefault => Identity == DefaultIdentity;
    public IEnumerable<string> ModelIds => new[] { Environment.Primary, Environment.BlendWith, EverythingElse.Primary, EverythingElse.BlendWith }
        .Where(id => id is not null).Select(id => id!);
    public bool UsesCustomModels => ModelIds.Any(id => !id.StartsWith("builtin:", StringComparison.Ordinal));

    /// <summary>The recipe that references a model, or null. Assigned models cannot be removed.</summary>
    public string? RecipeUsing(string modelId) =>
        Environment.Primary == modelId || Environment.BlendWith == modelId ? EnvironmentName
        : EverythingElse.Primary == modelId || EverythingElse.BlendWith == modelId ? EverythingElseName : null;

    public static string RemovalBlockedMessage(string recipeName) =>
        $"This model is currently used by the {recipeName} recipe.";

    public JsonObject ToJson() => new()
    {
        ["environment"] = Slots(Environment),
        ["everything_else"] = Slots(EverythingElse)
    };

    /// <summary>Reads a stored assignment. Anything unreadable is treated as Default in memory only;
    /// the stored value is never rewritten here.</summary>
    public static EnhanceRecipes FromJson(JsonNode? node)
    {
        if (node is not JsonObject data) return Default;
        try
        {
            return new EnhanceRecipes(Read(data["environment"]), Read(data["everything_else"]));
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or FormatException)
        {
            return Default;
        }
    }

    private static ModelRecipe Read(JsonNode? node)
    {
        if (node is not JsonObject slots) throw new ArgumentException("A recipe requires a Primary model.");
        var primary = slots["primary"]?.GetValue<string>() ?? throw new ArgumentException("A recipe requires a Primary model.");
        var blend = slots["blend_with"] is { } value ? value.GetValue<string>() : null;
        return new ModelRecipe(primary, string.IsNullOrWhiteSpace(blend) ? null : blend);
    }

    private static JsonObject Slots(ModelRecipe recipe) => new()
    {
        ["primary"] = recipe.Primary,
        ["blend_with"] = recipe.BlendWith
    };

    private static string Text(ModelRecipe recipe) =>
        recipe.BlendWith is null ? recipe.Primary : recipe.Primary + "+" + recipe.BlendWith;
}
