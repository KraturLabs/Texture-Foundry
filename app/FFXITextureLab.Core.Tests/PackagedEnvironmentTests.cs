using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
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
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void AncestorCheckIgnoresAppSandboxSidsButNotUsers()
    {
        static FileSystemAccessRule Rule(string sid, FileSystemRights rights, PropagationFlags propagation = PropagationFlags.None) =>
            new(new SecurityIdentifier(sid), rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, propagation, AccessControlType.Allow);

        // A capability SID with full control on C:\, as some PCs have.
        Assert.False(PackagedEnvironment.UnsafeAncestorRule(Rule("S-1-15-3-65536-1888954469-739942743-1668119174-2468466756-4239452838-1296943325-355587736-700089176", FileSystemRights.FullControl)));
        Assert.False(PackagedEnvironment.UnsafeAncestorRule(Rule("S-1-15-2-1", FileSystemRights.FullControl)));
        Assert.True(PackagedEnvironment.UnsafeAncestorRule(Rule("S-1-5-32-545", FileSystemRights.FullControl)));
        Assert.True(PackagedEnvironment.UnsafeAncestorRule(Rule("S-1-5-11", FileSystemRights.Delete)));
        Assert.False(PackagedEnvironment.UnsafeAncestorRule(Rule("S-1-5-32-545", FileSystemRights.ReadAndExecute)));
        Assert.False(PackagedEnvironment.UnsafeAncestorRule(Rule("S-1-5-11", FileSystemRights.Modify, PropagationFlags.InheritOnly)));
    }

    [Fact]
    public void SourceWorkerRetainsCheckoutLocalPython()
    {
        var root = Path.Combine(Path.GetTempPath(), "source-" + Guid.NewGuid().ToString("N"));
        Assert.Equal(Path.Combine(root, ".venv", "Scripts", "python.exe"), PackagedEnvironment.ResolvePython(root));
    }
}
