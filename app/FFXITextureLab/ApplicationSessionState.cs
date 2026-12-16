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
        RequireWritable(root);
        var settings = new ProcessingEngineSettings(root);
        var modelService = new CustomModelService(root);

        IReadOnlyList<CustomModelInfo> models = [];
        var modelsLoaded = false;
        Exception? modelsError = null;
        var modelsTimer = Stopwatch.StartNew();
        // Checking the model files can take long on a slow disk; Models lists them again when it is opened.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            models = await modelService.GetSessionModelsAsync(timeout.Token);
            modelsLoaded = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or CustomModelServiceException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException ||
            (error is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // Models reports the problem when it is opened; a list failure never blocks startup.
            modelsError = error;
        }
        modelsTimer.Stop();

        return new(root, settings, modelService, models, modelsLoaded, modelsTimer.ElapsedMilliseconds, modelsError);
    }

    private static void RequireWritable(string root)
    {
        try
        {
            var work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
            using var probe = new FileStream(Path.Combine(work, $".write-test-{Guid.NewGuid():N}"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (UnauthorizedAccessException error)
        {
            throw new UnauthorizedAccessException(
                $"Windows doesn’t let Texture Foundry save files in its own folder: {root}\n\n" +
                "Move the whole folder somewhere like C:\\Games, then double-click “Install FFXI Texture Foundry.cmd” there.",
                error);
        }
    }
}
