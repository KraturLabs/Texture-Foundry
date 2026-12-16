using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FFXITextureLab.Core;

/// <summary>Owner of config/inference.local.json: the processing session every worker inherits, plus the
/// persistent Enhance model recipes stored beside it. Absent or "auto" means the build setup installed (CUDA
/// for NVIDIA cards, DirectML for other cards), which the worker reads from its own environment; explicit
/// cuda/directml/vulkan values remain developer-only selections with no fallback.</summary>
public sealed class ProcessingEngineSettings
{
    public const string DefaultBackend = "auto";
    private readonly string _root;
    private string SettingsPath => Path.Combine(_root, "config", "inference.local.json");
    public string SessionBackend { get; }
    public string? Override { get; }
    public string DeviceId { get; }

    public ProcessingEngineSettings(string root)
    {
        _root = root;
        var settings = Read();
        var saved = Normalize(settings["backend"]?.GetValue<string>() ?? "auto");
        Override = Environment.GetEnvironmentVariable("FFXI_TEXTURE_FOUNDRY_GPU_BACKEND");
        SessionBackend = Override is null ? saved : Normalize(Override);
        DeviceId = Environment.GetEnvironmentVariable("FFXI_TEXTURE_FOUNDRY_VULKAN_DEVICE_ID")
            ?? settings["vulkan_device_id"]?.ToString() ?? "0";
    }

    private static string Normalize(string backend) => backend.Trim().ToLowerInvariant() switch
    {
        "auto" => "auto", "cuda" => "cuda", "vulkan" => "vulkan", "directml" => "directml",
        _ => throw new InvalidDataException("Unknown processing engine in inference settings.")
    };

    /// <summary>A damaged file (for example after a power cut) is set aside as .broken and the defaults are used.
    /// A file that is only locked still reports that.</summary>
    private JsonObject Read()
    {
        if (!File.Exists(SettingsPath)) return new JsonObject();
        var text = File.ReadAllText(SettingsPath);
        try
        {
            if (JsonNode.Parse(text) is JsonObject settings) return settings;
        }
        catch (JsonException) { }
        try { File.Move(SettingsPath, SettingsPath + ".broken", overwrite: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return new JsonObject();
    }

    /// <summary>The persistent Enhance model assignment, stored beside any developer selection.
    /// It is read fresh on every call so Models always reflects the stored recipes.</summary>
    public EnhanceRecipes ReadEnhanceRecipes() => EnhanceRecipes.FromJson(Read()["enhance_recipes"]);

    public void SaveEnhanceRecipes(EnhanceRecipes recipes)
    {
        var settings = Read();
        settings["enhance_recipes"] = recipes.ToJson();
        Write(settings);
    }

    private void Write(JsonObject settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        var temporary = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            File.Move(temporary, SettingsPath, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    /// <summary>Every worker receives this session's backend so a later settings edit cannot mix
    /// a different engine with the resident worker.</summary>
    public void ApplyTo(ProcessStartInfo start)
    {
        start.Environment["FFXI_TEXTURE_FOUNDRY_GPU_BACKEND"] = SessionBackend;
        start.Environment["FFXI_TEXTURE_FOUNDRY_VULKAN_DEVICE_ID"] = DeviceId;
    }
}
