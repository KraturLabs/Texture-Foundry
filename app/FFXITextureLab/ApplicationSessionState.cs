using System.Diagnostics;
using System.IO;
using FFXITextureLab.Core;

namespace FFXITextureLab;

/// <summary>
/// Stable settings and Model Library presentation facts resolved before the shell is shown.
/// Consequential operations still perform their own authoritative validation.
/// </summary>
internal sealed record ApplicationSessionState(
    string ProjectRoot,
    ProcessingEngineSettings EngineSettings,
    CustomModelService ModelService,
    IReadOnlyList<CustomModelInfo> Models,
    bool ModelsLoaded,
    long ModelsElapsedMilliseconds,
    Exception? ModelsError)
{
    public static async Task<ApplicationSessionState> CreateAsync(CancellationToken cancellationToken = default)
    {
        var root = ProjectLocator.FindProjectRoot();
        var settings = new ProcessingEngineSettings(root);
        var modelService = new CustomModelService(root);

        IReadOnlyList<CustomModelInfo> models = [];
        var modelsLoaded = false;
        Exception? modelsError = null;
        var modelsTimer = Stopwatch.StartNew();
        try
        {
            models = await modelService.GetSessionModelsAsync(cancellationToken);
            modelsLoaded = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or CustomModelServiceException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
        {
            // Models reports the problem when it is opened; a list failure never blocks startup.
            modelsError = error;
        }
        modelsTimer.Stop();

        return new(root, settings, modelService, models, modelsLoaded, modelsTimer.ElapsedMilliseconds, modelsError);
    }
}
