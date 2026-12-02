using System.Diagnostics;
using System.Text.Json;

namespace FFXITextureLab.Core;

public sealed record CustomModelInfo
{
    public string Id { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Family { get; init; } = "";
    public string Architecture { get; init; } = "";
    public int Scale { get; init; }
    public string FileFormat { get; init; } = "";
    public long SizeBytes { get; init; }
    public string Status { get; init; } = "";
    public string Health { get; init; } = "";
    public bool ValidationFresh { get; init; }
    public bool Duplicate { get; init; }
    public bool IsBuiltIn { get; init; }
    public bool Compatible => Health == "validated" && Status == "validated" && ValidationFresh;
    public string StatusLabel => Health != "validated" || Status != "validated" ? "Needs attention"
        : !ValidationFresh ? "Needs recheck" : "Compatible";
    public string StatusDetail => IsBuiltIn && !Compatible
        ? "This built-in model needs attention. Run the Texture Foundry installer again."
        : Health switch
    {
        "missing" => "The managed model file is missing. Import it again or remove this entry.",
        "corrupt" => "The managed model file has changed. Import the original file again or remove this entry.",
        "unreadable" => "This model could not be verified. Check the file and try again.",
        _ when Status != "validated" => "This model could not be verified.",
        _ when !ValidationFresh => "Recheck this model before comparing samples.",
        _ => "Ready to compare with Texture Foundry’s Default Models."
    };
    public string Summary => $"{Architecture} · {Scale}×" + (IsBuiltIn ? " · Built-in" : "") +
        (Compatible ? "" : $" · {StatusLabel}");
}

public sealed class CustomModelServiceException(string message) : Exception(message);

/// <summary>Thin process bridge to the sole managed Custom Models registry.</summary>
public sealed class CustomModelService
{
    private readonly string _projectRoot;
    private readonly string? _registryRoot;
    private readonly Func<string[], CancellationToken, Task<JsonElement>>? _commandRunner;
    private readonly SemaphoreSlim _sessionModelsGate = new(1, 1);
    private IReadOnlyList<CustomModelInfo>? _sessionModels;

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    public CustomModelService(string projectRoot, string? registryRoot = null)
    {
        _projectRoot = projectRoot;
        _registryRoot = registryRoot;
    }

    internal CustomModelService(
        string projectRoot,
        Func<string[], CancellationToken, Task<JsonElement>> commandRunner)
    {
        _projectRoot = projectRoot;
        _commandRunner = commandRunner;
    }

    public async Task<IReadOnlyList<CustomModelInfo>> ListAsync(CancellationToken token = default)
    {
        var result = await RunAsync(["list", "--include-built-ins"], token);
        return result.GetProperty("models").Deserialize<List<CustomModelInfo>>(JsonOptions) ?? [];
    }

    public async Task<IReadOnlyList<CustomModelInfo>> GetSessionModelsAsync(CancellationToken token = default)
    {
        if (Volatile.Read(ref _sessionModels) is { } cached) return cached;
        await _sessionModelsGate.WaitAsync(token);
        try
        {
            if (Volatile.Read(ref _sessionModels) is { } resolved) return resolved;
            var models = await ListAsync(token);
            Volatile.Write(ref _sessionModels, models);
            return models;
        }
        finally { _sessionModelsGate.Release(); }
    }

    public async Task<IReadOnlyList<CustomModelInfo>> RefreshSessionModelsAsync(CancellationToken token = default)
    {
        await _sessionModelsGate.WaitAsync(token);
        try
        {
            var models = await ListAsync(token);
            Volatile.Write(ref _sessionModels, models);
            return models;
        }
        finally { _sessionModelsGate.Release(); }
    }

    public async Task<CustomModelInfo> ImportAsync(string path, CancellationToken token = default)
    {
        var model = ReadModel(await RunAsync(["import", Path.GetFullPath(path)], token));
        Volatile.Write(ref _sessionModels, null);
        return model;
    }

    public async Task<CustomModelInfo> RevalidateAsync(string id, CancellationToken token = default)
    {
        var model = ReadModel(await RunAsync(["revalidate", id], token));
        Volatile.Write(ref _sessionModels, null);
        return model;
    }

    public async Task RemoveAsync(string id, CancellationToken token = default)
    {
        if (id.StartsWith("builtin:", StringComparison.Ordinal))
            throw new CustomModelServiceException("Built-in models cannot be removed.");
        _ = await RunAsync(["remove", id], token);
        Volatile.Write(ref _sessionModels, null);
    }

    private static CustomModelInfo ReadModel(JsonElement element) =>
        element.Deserialize<CustomModelInfo>(JsonOptions) ?? throw new InvalidDataException("The model service returned an empty result.");

    public static string RejectionMessage(string? code) => code switch
    {
        "unsupported-architecture" => "This model isn’t compatible with Texture Foundry. Its architecture is not supported.",
        "unsupported-scale" => "This model isn’t compatible with Texture Foundry. A 4× model is required.",
        "unsupported-channels" or "unsupported-purpose" or "unsupported-contract" or "unsupported-image-contract" =>
            "This model isn’t compatible with Texture Foundry. A 4× RGB image model is required.",
        "load-or-inference-failed" => "This model isn’t compatible with Texture Foundry. The file could not be read or checked safely.",
        "unsupported-on-this-card" => "This model can’t run on this graphics card. It works with an NVIDIA graphics card.",
        _ => "This model isn’t compatible with Texture Foundry. It could not be verified."
    };

    private async Task<JsonElement> RunAsync(string[] arguments, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_commandRunner is not null) return await _commandRunner(arguments, token);
        var python = PackagedEnvironment.ResolvePython(_projectRoot);
        var start = new ProcessStartInfo(python)
        {
            WorkingDirectory = _projectRoot, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment["PYTHONPATH"] = Path.Combine(_projectRoot, "src");
        start.Environment.Remove("PYTHONHOME");
        start.Environment["PYTHONNOUSERSITE"] = "1";
        start.Environment["FFXI_TEXTURE_FOUNDRY_GPU_BACKEND"] = "auto";
        start.ArgumentList.Add("-m");
        start.ArgumentList.Add("ffxi_texture_lab.custom_models");
        if (_registryRoot is not null)
        {
            start.ArgumentList.Add("--root");
            start.ArgumentList.Add(_registryRoot);
        }
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("The model service could not start.");
        var output = process.StandardOutput.ReadToEndAsync(token);
        var errors = process.StandardError.ReadToEndAsync(token);
        try { await process.WaitForExitAsync(token); }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        var json = await output;
        var diagnostic = await errors;
        token.ThrowIfCancellationRequested();
        JsonElement result;
        try
        {
            using var document = JsonDocument.Parse(json);
            result = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The model service did not return a valid result. " + diagnostic);
        }
        if (process.ExitCode != 0)
        {
            if (result.TryGetProperty("error", out var error) && error.TryGetProperty("code", out var code)
                && arguments[0] == "import" && code.GetString() != "custom-model-error")
                throw new CustomModelServiceException(RejectionMessage(code.GetString()));
            if (arguments[0] == "revalidate")
                throw new CustomModelServiceException("This model could not be verified. Import the original file again or remove this entry.");
            throw new InvalidDataException("The model service could not complete the operation. " + json + diagnostic);
        }
        return result;
    }
}
