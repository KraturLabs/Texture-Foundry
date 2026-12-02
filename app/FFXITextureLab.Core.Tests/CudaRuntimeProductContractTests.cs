using Xunit;

namespace FFXITextureLab.Core.Tests;

/// <summary>Texture Foundry 1.0 is a CUDA-only installed product: no runtime selection, no optional
/// component, no restart ceremony, and no Vulkan runtime in the package. Developer Vulkan/DirectML
/// source capability may remain dormant.</summary>
public sealed class CudaRuntimeProductContractTests
{
    private static string Repository()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "FFXITextureLab.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return directory!.FullName;
    }

    [Fact]
    public void SettingsExposesNoEngineSelectionOrOptionalComponent()
    {
        var xaml = File.ReadAllText(Path.Combine(Repository(), "app", "FFXITextureLab", "LibraryWindow.xaml"));
        foreach (var removed in new[]
        {
            "ProcessingEngineCombo", "AdvancedEngineChoice", "ProcessingEngineRestartPanel", "ProcessingEngineStateText",
            "AdvancedModelSupport", "Default (Vulkan)", "Advanced (CUDA)", "Processing engine", "Restart required",
            "InstallAdvancedModelSupportButton_Click", "RemoveAdvancedModelSupportButton_Click", "Check again",
        })
            Assert.DoesNotContain(removed, xaml, StringComparison.Ordinal);
        // The Settings page still opens directly on its maintenance tools.
        var options = xaml[xaml.IndexOf("x:Name=\"OptionsPage\"", StringComparison.Ordinal)..];
        Assert.Contains("Check enhanced textures", options, StringComparison.Ordinal);
    }

    [Fact]
    public void WindowCodeCarriesNoEngineOrComponentState()
    {
        var root = Path.Combine(Repository(), "app", "FFXITextureLab");
        // The dormant Vulkan size-limit sentence is pinned by the protected VulkanBudgetContractTests and
        // stays inside the failure classifier only; every other engine mention is gone.
        var window = File.ReadAllText(Path.Combine(root, "LibraryWindow.xaml.cs"));
        var classifierStart = window.IndexOf("private static string FriendlyEnhancementFailure(", StringComparison.Ordinal);
        var classifierEnd = window.IndexOf("    private ", classifierStart + 1, StringComparison.Ordinal);
        Assert.True(classifierStart > 0 && classifierEnd > classifierStart);
        var windowWithoutClassifier = window[..classifierStart] + window[classifierEnd..];
        foreach (var file in new[] { "LibraryWindow.xaml.cs", "LibraryWindow.Models.cs", "LibraryWindow.Packs.cs", "ApplicationSessionState.cs", "App.xaml.cs" })
        {
            var code = file == "LibraryWindow.xaml.cs" ? windowWithoutClassifier : File.ReadAllText(Path.Combine(root, file));
            foreach (var removed in new[]
            {
                "AdvancedModelSupport", "RefreshProcessingEngineState", "ProcessingEngineCombo", "RestartRequired",
                "EngineUnavailableReason", "WorkspaceAvailable", "ForEngine", "Advanced (CUDA)", "Default (Vulkan)", "Vulkan",
            })
                Assert.DoesNotContain(removed, code, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void CoreHasNoOptionalComponentPlumbing()
    {
        var core = Path.Combine(Repository(), "app", "FFXITextureLab.Core");
        Assert.False(File.Exists(Path.Combine(core, "AdvancedModelSupportService.cs")));
        Assert.False(File.Exists(Path.Combine(Repository(), "scripts", "advanced-model-support.ps1")));
        foreach (var file in new[] { "PythonWorker.cs", "CustomModelService.cs", "ProcessingEngineSettings.cs", "EnhanceRecipes.cs", "ModelRecipe.cs" })
        {
            var code = File.ReadAllText(Path.Combine(core, file));
            Assert.DoesNotContain("\"advanced\"", code, StringComparison.Ordinal);
            Assert.DoesNotContain("Advanced Model Support", code, StringComparison.Ordinal);
            Assert.DoesNotContain("Default (Vulkan)", code, StringComparison.Ordinal);
        }
        Assert.Contains("ResolvePython(_projectRoot)", File.ReadAllText(Path.Combine(core, "PythonWorker.cs")), StringComparison.Ordinal);
        Assert.Contains("ResolvePython(_projectRoot)", File.ReadAllText(Path.Combine(core, "CustomModelService.cs")), StringComparison.Ordinal);
        Assert.Equal("auto", ProcessingEngineSettings.DefaultBackend);
    }

    [Fact]
    public void PackagedRuntimeInstallsOneBuildChosenFromTheCard()
    {
        var scripts = Path.Combine(Repository(), "scripts");
        var environment = File.ReadAllText(Path.Combine(scripts, "PackagedEnvironment.cs"));
        Assert.Contains("requirements-advanced.txt", environment, StringComparison.Ordinal);
        Assert.DoesNotContain("component", environment, StringComparison.Ordinal);
        Assert.DoesNotContain("Advanced Model Support", environment, StringComparison.Ordinal);
        var setup = File.ReadAllText(Path.Combine(scripts, "setup-runtime.ps1"));
        Assert.Contains("Win32_VideoController", setup, StringComparison.Ordinal);
        Assert.True(setup.IndexOf("Win32_VideoController", StringComparison.Ordinal) < setup.IndexOf("download.pytorch.org", StringComparison.Ordinal));
        // NVIDIA cards get the CUDA build and every other card DirectML, whose graphs are converted on the PC.
        Assert.Contains("requirements-cuda.txt", setup, StringComparison.Ordinal);
        Assert.Contains("requirements-directml.txt", setup, StringComparison.Ordinal);
        Assert.Contains("ffxi_texture_lab.onnx_export --built-ins", setup, StringComparison.Ordinal);
        Assert.DoesNotContain("$env:FFXI_TEXTURE_FOUNDRY_GPU_BACKEND = 'cuda'", setup, StringComparison.Ordinal);
        Assert.DoesNotContain("Standard runtime contains optional inference packages", setup, StringComparison.Ordinal);
        var publisher = File.ReadAllText(Path.Combine(scripts, "publish-user-release.ps1"));
        Assert.Contains("defaultProcessing = 'auto'", publisher, StringComparison.Ordinal);
        Assert.Contains("converted model graphs must not ship", publisher, StringComparison.Ordinal);
        Assert.DoesNotContain("tf-ncnn.exe", publisher, StringComparison.Ordinal);
        Assert.DoesNotContain("VcRedistRoot", publisher, StringComparison.Ordinal);
        Assert.DoesNotContain("Advanced Model Support", publisher, StringComparison.Ordinal);
    }
}
