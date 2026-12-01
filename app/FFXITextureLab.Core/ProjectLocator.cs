using System.Text.Json;

namespace FFXITextureLab.Core;

public static class ProjectLocator
{
    public static string UserDataRoot() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FFXI Texture Foundry");

    public static string UserCacheRoot() => Path.Combine(UserDataRoot(), "cache");

    public static string CustomModelsRoot() => Path.Combine(UserDataRoot(), "custom-models");

    public static string FindProjectRoot(string? startingDirectory = null)
    {
        var overrideRoot = Environment.GetEnvironmentVariable("FFXI_TEXTURE_LAB_ROOT");
        if (!string.IsNullOrWhiteSpace(overrideRoot))
        {
            return ValidateRoot(overrideRoot);
        }

        var starts = new[]
        {
            startingDirectory,
            Environment.CurrentDirectory,
            AppContext.BaseDirectory,
        };

        // Component-based shipping packages own their runtime and Library even when
        // extracted beneath a source checkout. Legacy local publications keep their rule.
        foreach (var start in starts.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            var packagedRoot = FindAncestor(start!, IsComponentRuntime);
            if (packagedRoot is not null) return packagedRoot;
        }

        // A locally published runtime lives under work/releases inside the source project. Prefer
        // that durable project root over the nearer versioned runtime so publishing a new build
        // cannot make the desktop shortcut appear to lose its existing library.
        foreach (var start in starts.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            var developmentRoot = FindAncestor(start!, IsDevelopmentRoot);
            if (developmentRoot is not null)
            {
                return developmentRoot;
            }
            var runtimeRoot = FindAncestor(start!, IsRoot);
            if (runtimeRoot is not null)
            {
                return runtimeRoot;
            }
        }

        throw new DirectoryNotFoundException(
            "Could not find the FFXI Texture Foundry runtime root. Set FFXI_TEXTURE_LAB_ROOT to the application folder.");
    }

    private static string ValidateRoot(string root)
    {
        var fullPath = Path.GetFullPath(root);
        if (!IsRoot(fullPath))
        {
            throw new DirectoryNotFoundException(
                $"FFXI_TEXTURE_LAB_ROOT is not a Texture Foundry runtime root: {fullPath}");
        }

        return fullPath;
    }

    private static bool IsRoot(string path) =>
        File.Exists(Path.Combine(path, "pyproject.toml")) &&
        (File.Exists(Path.Combine(path, SourceMarker)) ||
         File.Exists(Path.Combine(path, "texturelab.runtime.json")));

    // A source checkout has the solution file; release packages never ship it.
    private const string SourceMarker = "FFXITextureLab.slnx";

    private static bool IsDevelopmentRoot(string path) =>
        File.Exists(Path.Combine(path, "pyproject.toml")) &&
        File.Exists(Path.Combine(path, SourceMarker));

    private static bool IsComponentRuntime(string path)
    {
        var manifest = Path.Combine(path, "texturelab.runtime.json");
        if (!File.Exists(manifest) || !File.Exists(Path.Combine(path, "pyproject.toml"))) return false;
        using var document = JsonDocument.Parse(File.ReadAllText(manifest));
        return document.RootElement.TryGetProperty("runtimeArchitecture", out var version) &&
            version.TryGetInt32(out var value) && value == 2;
    }

    private static string? FindAncestor(string start, Func<string, bool> predicate)
    {
        var current = new DirectoryInfo(Path.GetFullPath(start));
        while (current is not null)
        {
            if (predicate(current.FullName))
            {
                return current.FullName;
            }
            current = current.Parent;
        }
        return null;
    }
}
