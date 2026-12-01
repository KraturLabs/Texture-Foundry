namespace FFXITextureLab.Core;

public static class GameRootPreference
{
    public static string? Select(
        IEnumerable<PackProject> projects,
        Func<string, bool>? directoryExists = null)
    {
        directoryExists ??= Directory.Exists;
        return projects
            .Where(project => directoryExists(project.GameRootPath))
            .OrderByDescending(project => project.InstalledActive)
            .ThenByDescending(project => project.UpdatedAtUtc)
            .Select(project => project.GameRootPath)
            .FirstOrDefault();
    }
}
