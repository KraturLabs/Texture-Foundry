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
}
