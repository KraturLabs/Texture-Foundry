using System.Text;
using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class PythonWorkerSessionTests
{
    [Fact]
    public async Task EnhancementProcessSessionHasOneExplicitOwnerAndCanBeReopened()
    {
        var worker = new PythonWorker(Path.GetTempPath());
        var first = worker.BeginEnhancementProcessSession();

        Assert.Throws<InvalidOperationException>(() => worker.BeginEnhancementProcessSession());

        await first.DisposeAsync();
        await using var second = worker.BeginEnhancementProcessSession();
    }

    [Fact]
    public void WorkerFailureNamesNativeCrashesAndReadsOnnxRuntimeStderr()
    {
        // onnxruntime's UTF-16 warning read as UTF-8: ESC, NUL, colour codes (GitHub #5).
        var utf16 = Encoding.UTF8.GetString(Encoding.Unicode.GetBytes("\x1b[0;93mOrt warning\x1b[m\n"));

        Assert.Contains("0xC0000005", PythonWorker.WorkerFailureMessage(unchecked((int)0xC0000005), utf16, "Worker"));
        Assert.Equal("Ort warning", PythonWorker.WorkerFailureMessage(1, utf16, "Worker"));
        Assert.Equal("Worker failed with exit code 1.", PythonWorker.WorkerFailureMessage(1, "\0\n", "Worker"));
    }

    [Fact]
    public void DirectMlFollowsTheInstalledPyTorchNotLeftoverGraphs()
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-engine-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Left by an earlier DirectML setup in the same folder.
            Directory.CreateDirectory(Path.Combine(root, "models", "pbrify"));
            File.WriteAllText(Path.Combine(root, "models", "pbrify", "4x-PBRify_UpscalerV4-directml-opset17.onnx.json"), "{}");
            var packages = Path.Combine(root, ".venv", "Lib", "site-packages");
            var cuda = Directory.CreateDirectory(Path.Combine(packages, "torch-2.13.0+cu130.dist-info"));

            Assert.False(new PythonWorker(root).UsesDirectMl);
            Assert.EndsWith("PBRFusion4.safetensors", new PythonWorker(root).NormalMapModelPath);

            cuda.Delete();
            Directory.CreateDirectory(Path.Combine(packages, "torch-2.13.0.dist-info"));
            Assert.True(new PythonWorker(root).UsesDirectMl);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void WorkersTalkUtf8()
    {
        var start = new System.Diagnostics.ProcessStartInfo("python");
        PythonWorker.SetPythonEnvironment(start, Path.GetTempPath());
        Assert.Equal("utf-8", start.Environment["PYTHONIOENCODING"]);
        Assert.Equal(Encoding.UTF8, start.StandardOutputEncoding);
        Assert.Equal(Encoding.UTF8, start.StandardErrorEncoding);
    }
}
