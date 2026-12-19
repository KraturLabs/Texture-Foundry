using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace FFXITextureLab.Core;

public sealed class LibraryDatabaseBusyException : InvalidOperationException
{
    public const string UserMessage =
        "Texture Foundry is still checking or updating its library. " +
        "Wait for the current installation check or texture operation to finish, then try again.";

    public LibraryDatabaseBusyException(Exception? innerException = null)
        : base(UserMessage, innerException)
    {
    }
}

public static class LibraryDatabaseErrors
{
    public static bool IsLockContention(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error is LibraryDatabaseBusyException ||
               error is SqliteException { SqliteErrorCode: 5 or 6 } ||
               error.InnerException is not null && IsLockContention(error.InnerException);
    }

    private static bool IsDamaged(Exception error) =>
        error is SqliteException { SqliteErrorCode: 11 or 26 } ||   // SQLITE_CORRUPT, SQLITE_NOTADB
        error.InnerException is not null && IsDamaged(error.InnerException);

    /// <summary>Renaming the storage folder is offered as starting over, never as a repair.</summary>
    public static string CannotOpen(string reason) =>
        "Your texture library could not be opened. Your saved textures have not been deleted.\n\n" +
        "If you have a backup of the library.sqlite3 file, restore it before starting Texture Foundry again.\n\n" +
        "Without a backup, you can start over with an empty library: close Texture Foundry and rename the work\\storage " +
        "folder. This does not repair your library. The renamed folder keeps your previous textures, but Texture " +
        "Foundry can no longer use them, and you will need to add your games and enhance textures again.\n\n" +
        $"Reason: {reason}";

    public static string FriendlyMessage(Exception error) =>
        IsLockContention(error) ? LibraryDatabaseBusyException.UserMessage :
        IsDamaged(error) ? CannotOpen($"work\\storage\\library.sqlite3 is damaged. {error.Message}") :
        error.Message;
}

public static class InstallationActionAvailability
{
    public static bool CanMutate(
        bool startupCatalogWorkRunning,
        bool installationWorkRunning,
        bool packSyncRunning,
        bool enhancementRunning,
        bool locationWorkRunning = false) =>
        !startupCatalogWorkRunning &&
        !installationWorkRunning &&
        !packSyncRunning &&
        !enhancementRunning &&
        !locationWorkRunning;
}

internal static class LibraryDatabaseWriteCoordinator
{
    private static readonly ConcurrentDictionary<string, object> Gates =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan InternalWriterWait = TimeSpan.FromSeconds(30);
    private static readonly int[] BusyRetryDelaysMilliseconds = [75, 200];

    public static void Execute(string databasePath, Action action, CancellationToken cancellationToken = default) =>
        Execute<object?>(databasePath, () =>
        {
            action();
            return null;
        }, cancellationToken);

    public static T Execute<T>(
        string databasePath,
        Func<T> action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        using var lease = Acquire(databasePath, cancellationToken);
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return action();
            }
            catch (SqliteException error) when (
                LibraryDatabaseErrors.IsLockContention(error) &&
                attempt < BusyRetryDelaysMilliseconds.Length)
            {
                cancellationToken.WaitHandle.WaitOne(BusyRetryDelaysMilliseconds[attempt]);
            }
            catch (SqliteException error) when (LibraryDatabaseErrors.IsLockContention(error))
            {
                throw new LibraryDatabaseBusyException(error);
            }
        }
    }

    public static IDisposable Acquire(string databasePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var gate = Gates.GetOrAdd(Path.GetFullPath(databasePath), static _ => new object());
        var stopwatch = Stopwatch.StartNew();
        while (!Monitor.TryEnter(gate, TimeSpan.FromMilliseconds(50)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stopwatch.Elapsed >= InternalWriterWait)
            {
                throw new LibraryDatabaseBusyException();
            }
        }
        return new MonitorLease(gate);
    }

    private sealed class MonitorLease(object gate) : IDisposable
    {
        private object? _gate = gate;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _gate, null) is { } heldGate)
            {
                Monitor.Exit(heldGate);
            }
        }
    }
}
