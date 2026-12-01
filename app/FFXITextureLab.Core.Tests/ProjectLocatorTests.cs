using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class ProjectLocatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ffxi-project-locator-{Guid.NewGuid():N}");

    [Fact]
    public void FindsSourceRootFromNestedDirectory()
    {
        var nested = Path.Combine(_root, "app", "bin");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(_root, "pyproject.toml"), "[project]");
        File.WriteAllText(Path.Combine(_root, "FFXITextureLab.slnx"), "context");

        Assert.Equal(_root, ProjectLocator.FindProjectRoot(nested));
    }

    [Fact]
    public void FindsPackagedRuntimeRootWithoutProjectContext()
    {
        var nested = Path.Combine(_root, "app");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(_root, "pyproject.toml"), "[project]");
        File.WriteAllText(Path.Combine(_root, "texturelab.runtime.json"), "{}");

        Assert.Equal(_root, ProjectLocator.FindProjectRoot(nested));
    }

    [Fact]
    public void LocalPublishedRuntimeKeepsUsingTheDurableSourceLibraryRoot()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "pyproject.toml"), "[project]");
        File.WriteAllText(Path.Combine(_root, "FFXITextureLab.slnx"), "context");
        var release = Path.Combine(_root, "work", "releases", "versioned-runtime");
        var app = Path.Combine(release, "app");
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(release, "pyproject.toml"), "[project]");
        File.WriteAllText(Path.Combine(release, "texturelab.runtime.json"), "{}");

        Assert.Equal(_root, ProjectLocator.FindProjectRoot(app));
    }

    [Fact]
    public void UserCacheRootIsIndependentOfProjectRoot()
    {
        var cache = ProjectLocator.UserCacheRoot();

        Assert.EndsWith(Path.Combine("FFXI Texture Foundry", "cache"), cache,
            StringComparison.OrdinalIgnoreCase);
        Assert.False(cache.Contains(Path.DirectorySeparatorChar + "work" + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase));
        Assert.False(cache.Contains("Texture Foundry\\main", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CustomModelsUseTheCentralPerUserDataRoot()
    {
        var models = ProjectLocator.CustomModelsRoot();

        Assert.Equal(Path.Combine(ProjectLocator.UserDataRoot(), "custom-models"), models);
        Assert.DoesNotContain(Path.DirectorySeparatorChar + "work" + Path.DirectorySeparatorChar,
            models, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ComponentPackageNeverBorrowsAnAncestorSourceRuntimeOrLibrary()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "pyproject.toml"), "[project]");
        File.WriteAllText(Path.Combine(_root, "FFXITextureLab.slnx"), "context");
        var release = Path.Combine(_root, "work", "package");
        var app = Path.Combine(release, "app");
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(release, "pyproject.toml"), "[project]");
        File.WriteAllText(Path.Combine(release, "texturelab.runtime.json"), "{\"runtimeArchitecture\":2}");
        Assert.Equal(release, ProjectLocator.FindProjectRoot(app));
    }


    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
        GC.SuppressFinalize(this);
    }
}
