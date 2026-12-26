using System.Reflection;
using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class PackagedEnvironmentTests
{
    [Fact]
    public void WorkerUsesTheSameActivatedReferenceAndRefusesIncompleteSetup()
    {
        var release = Path.Combine(Path.GetTempPath(), "tf-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(release, "runtime", "python"));
        File.WriteAllText(Path.Combine(release, "requirements.txt"), "fixture==1");
        File.WriteAllText(Path.Combine(release, "requirements-advanced.txt"), "torch==fixture");
        File.WriteAllText(Path.Combine(release, "runtime", "python", "provenance.json"), "fixture");
        File.WriteAllText(Path.Combine(release, "texturelab.runtime.json"), "{}");
        using var environment = new PackagedEnvironment(release);
        try
        {
            environment.BeginSetup();
            environment.Dispose();
            Assert.Throws<IOException>(() => new PythonWorker(release));
            environment.BeginSetup();
            Directory.CreateDirectory(Path.GetDirectoryName(environment.Python)!);
            File.WriteAllText(environment.Python, "not executed by this path-resolution test");
            environment.Activate();
            environment.Dispose();
            var worker = new PythonWorker(release);
            var path = typeof(PythonWorker).GetField("_pythonPath", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(worker);
            Assert.Equal(PackagedEnvironment.ResolvePython(release), path);
            Assert.Equal(environment.Python, path);
            Assert.StartsWith(Path.Combine(PackagedEnvironment.PublicRoot(), ".tf-"), environment.Root);
        }
        finally
        {
            environment.Dispose();
            environment.BeginSetup();
            environment.ResetIncomplete();
            environment.Dispose();
            Assert.Equal(PackagedEnvironment.PublicRoot(), Path.GetDirectoryName(environment.Root));
            Directory.Delete(environment.Root, true);
            Directory.Delete(release, true);
        }
    }

    [Fact]
    public void SourceWorkerRetainsCheckoutLocalPython()
    {
        var root = Path.Combine(Path.GetTempPath(), "source-" + Guid.NewGuid().ToString("N"));
        Assert.Equal(Path.Combine(root, ".venv", "Scripts", "python.exe"), PackagedEnvironment.ResolvePython(root));
    }
}
