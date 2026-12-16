using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FFXITextureLab.Core;

public static class FileHash
{
    public static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}

public static class PathGuard
{
    public static void EnsureInside(string path, string root, string message)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        if (Path.IsPathRooted(relative) || relative.Equals("..", StringComparison.Ordinal) ||
            relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(message);
        }
    }
}

public static class AtomicJsonFile
{
    public static void Write<T>(string path, T value, JsonSerializerOptions options)
    {
        var fullPath = Path.GetFullPath(path);
        var lockKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            fullPath.ToUpperInvariant()))).ToLowerInvariant()[..24];
        using var writeMutex = new Mutex(false, $@"Local\KraturLabs.FFXITextureLab.File.{lockKey}");
        var ownsMutex = false;
        try
        {
            try
            {
                ownsMutex = writeMutex.WaitOne(TimeSpan.FromSeconds(30), exitContext: false);
            }
            catch (AbandonedMutexException)
            {
                ownsMutex = true;
            }
            if (!ownsMutex)
            {
                throw new IOException($"Timed out waiting to save: {fullPath}");
            }
            WriteUnlocked(fullPath, value, options);
        }
        finally
        {
            if (ownsMutex)
            {
                writeMutex.ReleaseMutex();
            }
        }
    }

    private static void WriteUnlocked<T>(string fullPath, T value, JsonSerializerOptions options)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var temporary = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, options) + Environment.NewLine));
                // Without this a power cut can keep the rename but lose the bytes, leaving a file of zeros.
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, fullPath, true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}
