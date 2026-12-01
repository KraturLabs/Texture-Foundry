using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace FFXITextureLab.Core;

public sealed record ActiveDatPath(
    string RelativePath,
    string SourcePath,
    IReadOnlyList<int> FileIds,
    bool Exists);

public sealed record ActiveTableInventory(
    string GameRoot,
    string TableFingerprint,
    int TableBankCount,
    IReadOnlyList<ActiveDatPath> Paths);

public sealed record GameLocation(
    string Id,
    string DisplayName,
    string GameRoot,
    bool Enabled,
    string? TableFingerprint,
    string? SourceFingerprint,
    DateTimeOffset? LastReconciledAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record LocationReconciliationSummary(
    string LocationId,
    string SourceFingerprint,
    int ActivePathCount,
    int HashedFileCount,
    int ReusedHashCount,
    int UnchangedFileCount,
    int ChangedFileCount,
    int ChangedMappingCount,
    int NewMappingCount,
    int MissingFileCount,
    int RemovedMappingCount,
    int InsertedRowCount,
    int UpdatedRowCount,
    int DeletedRowCount,
    int ExactSharedPathCount,
    int DivergentSharedPathCount,
    int LocationOnlyPathCount,
    int OtherLocationOnlyPathCount,
    TimeSpan Elapsed);

public sealed record LocationRemovalSummary(
    string LocationId,
    int InventoryRows,
    int ScopedMembershipRows,
    int QueueRows,
    int PackMembershipRows,
    int LauncherConnections,
    int CatalogBindings,
    int RemovedSelections,
    int RemovedLogicalNodes,
    TimeSpan Elapsed);

public sealed record ActiveDatPageRow(
    string RelativePath,
    long? ByteCount,
    string? Sha256,
    bool Exists);

public sealed record LibraryObject(string Sha256, long ByteCount, string Path);

public sealed record LibraryObjectVerification(
    bool NewlyInserted,
    bool FullReadPerformed,
    long ByteCount,
    long MtimeUtcTicks);

public sealed record VerifiedLibraryObject(
    LibraryObject Object,
    LibraryObjectVerification Verification);

public sealed record LibraryProgress(
    string Phase,
    int Completed,
    int Total,
    string Message,
    string? DetailPhase = null,
    string? SourcePath = null,
    int? CurrentItemCompleted = null,
    int? CurrentItemTotal = null,
    string? GpuWorkloadMode = null);

public sealed record LibraryObjectVerificationSummary(
    int ObjectCount,
    long ByteCount,
    TimeSpan Elapsed);

public sealed record LocationPairOverlap(
    string LeftLocation,
    string RightLocation,
    int SharedPathCount,
    int ExactSharedPathCount,
    int DivergentSharedPathCount,
    int LeftOnlyPathCount,
    int RightOnlyPathCount);

public sealed record FederatedOverlapReport(
    int LocationCount,
    int UnionPathCount,
    int CommonPathCount,
    int CommonExactPathCount,
    IReadOnlyList<LocationPairOverlap> Pairs);

public static class ActiveDatTableScanner
{
    private static readonly Regex RomBankPattern = new(
        "^ROM([1-9][0-9]*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly string[][] KnownGameRootSuffixes =
    [
        ["FINAL FANTASY XI"],
        ["Game", "FINAL FANTASY XI"],
        ["Game", "SquareEnix", "FINAL FANTASY XI"],
        ["SquareEnix", "FINAL FANTASY XI"],
        ["client", "game", "FINAL FANTASY XI"],
        ["client", "game", "SquareEnix", "FINAL FANTASY XI"],
    ];

    public static string ResolveGameRoot(string selectedFolder)
    {
        if (string.IsNullOrWhiteSpace(selectedFolder))
        {
            throw new ArgumentException("Choose an FFXI installation folder.", nameof(selectedFolder));
        }
        var selected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selectedFolder.Trim()));
        if (HasPrimaryTablePair(selected))
        {
            return selected;
        }
        foreach (var suffix in KnownGameRootSuffixes)
        {
            var candidate = Path.Combine([selected, .. suffix]);
            if (HasPrimaryTablePair(candidate))
            {
                return Path.TrimEndingDirectorySeparator(candidate);
            }
        }
        return selected;
    }

    private static bool HasPrimaryTablePair(string path) =>
        File.Exists(Path.Combine(path, "FTABLE.DAT")) &&
        File.Exists(Path.Combine(path, "VTABLE.DAT"));

    public static ActiveTableInventory Scan(
        string gameRootPath,
        CancellationToken cancellationToken = default,
        IReadOnlySet<string>? excludedPaths = null)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameRootPath));
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"The FFXI installation does not exist: {root}");
        }

        ushort[]? mergedPaths = null;
        byte[]? mergedVolumes = null;
        var banks = 0;
        using var fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (bank, folder, suffix) in DiscoverTableBanks(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ftablePath = Path.Combine(folder, $"FTABLE{suffix}.DAT");
            var vtablePath = Path.Combine(folder, $"VTABLE{suffix}.DAT");
            var hasFtable = File.Exists(ftablePath);
            var hasVtable = File.Exists(vtablePath);
            if (!hasFtable && !hasVtable)
            {
                if (bank == 1)
                {
                    throw new InvalidDataException("The selected installation has no FTABLE.DAT/VTABLE.DAT pair.");
                }
                continue;
            }
            if (!hasFtable || !hasVtable)
            {
                throw new InvalidDataException($"FFXI file-table bank {bank} is incomplete.");
            }

            var ftable = File.ReadAllBytes(ftablePath);
            var vtable = File.ReadAllBytes(vtablePath);
            if (ftable.Length != vtable.Length * 2)
            {
                throw new InvalidDataException(
                    $"FFXI file-table bank {bank} has mismatched sizes: {ftable.Length} FTABLE bytes, {vtable.Length} VTABLE bytes.");
            }
            if (mergedPaths is null)
            {
                mergedPaths = new ushort[vtable.Length];
                mergedVolumes = new byte[vtable.Length];
            }
            else if (vtable.Length != mergedPaths.Length)
            {
                throw new InvalidDataException(
                    $"FFXI file-table bank {bank} has {vtable.Length} rows; expected {mergedPaths.Length}.");
            }

            fingerprint.AppendData([(byte)bank]);
            fingerprint.AppendData(ftable);
            fingerprint.AppendData(vtable);
            banks++;
            for (var fileId = 0; fileId < vtable.Length; fileId++)
            {
                var volume = vtable[fileId];
                if (volume == 0)
                {
                    continue;
                }
                if (volume != bank)
                {
                    throw new InvalidDataException(
                        $"FFXI VTABLE bank {bank} row {fileId} names unexpected ROM{volume}.");
                }
                mergedVolumes![fileId] = volume;
                mergedPaths![fileId] = BinaryPrimitives.ReadUInt16LittleEndian(ftable.AsSpan(fileId * 2, 2));
            }
        }

        var fileIdsByPath = new SortedDictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (var fileId = 0; fileId < mergedPaths!.Length; fileId++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var volume = mergedVolumes![fileId];
            if (volume == 0)
            {
                continue;
            }
            var encoded = mergedPaths[fileId];
            var rom = volume == 1 ? "ROM" : $"ROM{volume}";
            var relative = $"{rom}/{encoded >> 7}/{encoded & 0x7F}.DAT";
            if (excludedPaths?.Contains(relative) == true)
            {
                continue;
            }
            if (!fileIdsByPath.TryGetValue(relative, out var ids))
            {
                ids = [];
                fileIdsByPath.Add(relative, ids);
            }
            ids.Add(fileId);
        }

        var rows = fileIdsByPath.Select(pair =>
        {
            var sourcePath = Path.Combine(root, pair.Key.Replace('/', Path.DirectorySeparatorChar));
            return new ActiveDatPath(pair.Key, sourcePath, pair.Value, File.Exists(sourcePath));
        }).ToArray();
        return new ActiveTableInventory(
            root,
            Convert.ToHexString(fingerprint.GetHashAndReset()).ToLowerInvariant(),
            banks,
            rows);
    }

    private static IReadOnlyList<(int Bank, string Folder, string Suffix)> DiscoverTableBanks(string root)
    {
        var rows = new List<(int Bank, string Folder, string Suffix)>
        {
            (1, root, string.Empty),
        };
        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            var match = RomBankPattern.Match(Path.GetFileName(folder));
            if (!match.Success ||
                !int.TryParse(match.Groups[1].Value, out var bank) ||
                bank is < 2 or > byte.MaxValue)
            {
                continue;
            }
            rows.Add((bank, folder, bank.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        return rows.OrderBy(row => row.Bank).ToArray();
    }
}

public sealed partial class FederatedLibrary : IDisposable
{
    public const int SchemaVersion = 7;
    private readonly SqliteConnection _connection;
    private bool _disposed;

    public FederatedLibrary(string libraryRoot)
    {
        Root = Path.GetFullPath(libraryRoot);
        ObjectRoot = Path.Combine(Root, "objects");
        ViewRoot = Path.Combine(Root, "views");
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(ObjectRoot);
        Directory.CreateDirectory(ViewRoot);
        DatabasePath = Path.Combine(Root, "library.sqlite3");
        FederatedLibraryMigration.RecoverAndMigrateIfNeeded(Root, DatabasePath);
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 1,
        }.ToString());
        try
        {
            _connection.Open();
            Execute("PRAGMA foreign_keys=ON;");
            EnsureSchemaVersionCanOpen();
            ExecuteSerializedWrite(() =>
            {
                Execute("PRAGMA journal_mode=WAL;");
                InitializeSchema();
            });
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    public string Root { get; }
    public string DatabasePath { get; }
    public string ObjectRoot { get; }
    public string ViewRoot { get; }

    public static string DefaultRoot(string projectRoot) =>
        Path.Combine(Path.GetFullPath(projectRoot), "work", "storage");

    /// <summary>
    /// The pre-1.0 storage folder name. Only <see cref="FederatedLibraryRelocation"/> uses it to
    /// move an existing library to <see cref="DefaultRoot"/> once.
    /// </summary>
    internal static string LegacyDefaultRoot(string projectRoot) =>
        Path.Combine(Path.GetFullPath(projectRoot), "work", "federated-library");

    public GameLocation RegisterLocation(string displayName, string gameRootPath)
    {
        displayName = displayName.Trim();
        if (displayName.Length is < 1 or > 80)
        {
            throw new ArgumentException("Give the game location a name of 80 characters or fewer.", nameof(displayName));
        }
        var gameRoot = ActiveDatTableScanner.ResolveGameRoot(gameRootPath);
        _ = ActiveDatTableScanner.Scan(gameRoot, CancellationToken.None);
        var existingLocation = Locations().FirstOrDefault(location =>
            location.GameRoot.Equals(gameRoot, StringComparison.OrdinalIgnoreCase));
        if (existingLocation is not null)
        {
            throw new InvalidOperationException(
                $"{existingLocation.DisplayName} already uses this FFXI installation. Use its existing card instead.");
        }
        EnsureFilesystemNameIsUnique(displayName, exceptLocationId: null);
        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        using var command = _connection.CreateCommand();
        command.CommandText = """
            INSERT INTO locations(id, display_name, game_root, enabled, updated_at_utc)
            VALUES ($id, $name, $root, 1, $updated);
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$name", displayName);
        command.Parameters.AddWithValue("$root", gameRoot);
        command.Parameters.AddWithValue("$updated", now.ToString("O"));
        try
        {
            ExecuteSerializedWrite(command.ExecuteNonQuery);
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 19)
        {
            throw new InvalidOperationException("Location names and game roots must be unique.", error);
        }
        return new GameLocation(id, displayName, gameRoot, true, null, null, null, now);
    }

    public IReadOnlyList<GameLocation> Locations()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT id, display_name, game_root, enabled, table_fingerprint, source_fingerprint,
                   last_reconciled_at_utc, updated_at_utc
            FROM locations ORDER BY display_name COLLATE NOCASE;
            """;
        using var reader = command.ExecuteReader();
        var rows = new List<GameLocation>();
        while (reader.Read())
        {
            rows.Add(new GameLocation(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : DateTimeOffset.Parse(reader.GetString(6)),
                DateTimeOffset.Parse(reader.GetString(7))));
        }
        return rows;
    }

    public LauncherConnection AddLauncherConnection(
        string locationId,
        LauncherKind kind,
        string launcherRoot,
        string? configRelativePath = null)
    {
        if (!Locations().Any(location => location.Id.Equals(locationId, StringComparison.Ordinal)))
        {
            throw new KeyNotFoundException($"Unknown game location: {locationId}");
        }
        var root = LauncherIntegration.ValidateLauncherRoot(kind, launcherRoot);
        var relative = string.IsNullOrWhiteSpace(configRelativePath)
            ? string.Empty
            : configRelativePath.Trim();
        var sameKind = LauncherConnections(locationId)
            .Where(connection => connection.Kind == kind)
            .ToArray();
        if (sameKind.Length > 1)
        {
            throw new InvalidOperationException(
                $"This game has multiple {LauncherIntegration.DisplayName(kind)} folders from an older setup. " +
                "Remove the extra launcher connections before choosing a replacement folder.");
        }
        if (sameKind.Length == 1)
        {
            var existing = sameKind[0];
            if (existing.LauncherRoot.Equals(root, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.ConfigRelativePath ?? string.Empty, relative, StringComparison.OrdinalIgnoreCase))
            {
                return existing;
            }
            var updated = DateTimeOffset.UtcNow;
            using var update = _connection.CreateCommand();
            update.CommandText = """
                UPDATE launcher_connections
                SET launcher_root=$root,config_relative_path=$config,enabled=1,updated_at_utc=$updated
                WHERE id=$id;
                """;
            update.Parameters.AddWithValue("$root", root);
            update.Parameters.AddWithValue("$config", relative);
            update.Parameters.AddWithValue("$updated", updated.ToString("O"));
            update.Parameters.AddWithValue("$id", existing.Id);
            if (ExecuteSerializedWrite(update.ExecuteNonQuery) != 1)
            {
                throw new InvalidOperationException("The existing launcher connection changed while it was being updated.");
            }
            return existing with
            {
                LauncherRoot = root,
                ConfigRelativePath = relative.Length == 0 ? null : relative,
                Enabled = true,
                UpdatedAtUtc = updated,
            };
        }
        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        using var command = _connection.CreateCommand();
        command.CommandText = """
            INSERT INTO launcher_connections(
              id,location_id,kind,launcher_root,config_relative_path,enabled,updated_at_utc)
            VALUES($id,$location,$kind,$root,$config,1,$updated);
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$location", locationId);
        command.Parameters.AddWithValue("$kind", kind.ToString().ToLowerInvariant());
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$config", relative);
        command.Parameters.AddWithValue("$updated", now.ToString("O"));
        ExecuteSerializedWrite(command.ExecuteNonQuery);
        return new LauncherConnection(id, locationId, kind, root,
            relative.Length == 0 ? null : relative, true, now);
    }

    public IReadOnlyList<LauncherConnection> LauncherConnections(string? locationId = null)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = locationId is null
            ? """
              SELECT id,location_id,kind,launcher_root,config_relative_path,enabled,updated_at_utc
              FROM launcher_connections ORDER BY kind,launcher_root COLLATE NOCASE;
              """
            : """
              SELECT id,location_id,kind,launcher_root,config_relative_path,enabled,updated_at_utc
              FROM launcher_connections WHERE location_id=$location
              ORDER BY kind,launcher_root COLLATE NOCASE;
              """;
        if (locationId is not null)
        {
            command.Parameters.AddWithValue("$location", locationId);
        }
        using var reader = command.ExecuteReader();
        var rows = new List<LauncherConnection>();
        while (reader.Read())
        {
            if (!Enum.TryParse<LauncherKind>(reader.GetString(2), ignoreCase: true, out var kind))
            {
                throw new InvalidDataException($"Unknown launcher kind: {reader.GetString(2)}");
            }
            var relative = reader.GetString(4);
            rows.Add(new LauncherConnection(
                reader.GetString(0), reader.GetString(1), kind, reader.GetString(3),
                relative.Length == 0 ? null : relative, reader.GetBoolean(5),
                DateTimeOffset.Parse(reader.GetString(6))));
        }
        return rows;
    }

    public void RemoveLauncherConnection(string connectionId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "DELETE FROM launcher_connections WHERE id=$id;";
        command.Parameters.AddWithValue("$id", connectionId);
        if (ExecuteSerializedWrite(command.ExecuteNonQuery) != 1)
        {
            throw new KeyNotFoundException($"Unknown launcher connection: {connectionId}");
        }
    }

    public void RenameLocation(string locationId, string displayName)
    {
        displayName = displayName.Trim();
        if (displayName.Length is < 1 or > 80)
        {
            throw new ArgumentException("Give the game location a name of 80 characters or fewer.", nameof(displayName));
        }
        EnsureFilesystemNameIsUnique(displayName, locationId);
        using var command = _connection.CreateCommand();
        command.CommandText = """
            UPDATE locations SET display_name=$name,updated_at_utc=$updated WHERE id=$id;
            """;
        command.Parameters.AddWithValue("$name", displayName);
        command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", locationId);
        if (ExecuteSerializedWrite(command.ExecuteNonQuery) != 1)
        {
            throw new KeyNotFoundException($"Unknown game location: {locationId}");
        }
    }

    public void SetLocationEnabled(string locationId, bool enabled)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            UPDATE locations SET enabled=$enabled,updated_at_utc=$updated WHERE id=$id;
            """;
        command.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
        command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", locationId);
        if (ExecuteSerializedWrite(command.ExecuteNonQuery) != 1)
        {
            throw new KeyNotFoundException($"Unknown game location: {locationId}");
        }
    }

    public LocationRemovalSummary RemoveLocation(string locationId)
    {
        var started = DateTimeOffset.UtcNow;
        return ExecuteSerializedWrite(() =>
        {
            using var transaction = _connection.BeginTransaction();
            try
            {
                if (CountRows(transaction, "locations", "id", locationId) != 1)
                {
                    throw new KeyNotFoundException($"Unknown game location: {locationId}");
                }

                var inventory = CountRows(transaction, "installation_inventory", "location_id", locationId);
                var membership = CountRows(transaction, "logical_location_path_membership", "location_id", locationId);
                var queue = CountRows(transaction, "enhancement_queue", "location_id", locationId);
                var pack = CountRows(transaction, "pack_membership", "location_id", locationId);
                var launchers = CountRows(transaction, "launcher_connections", "location_id", locationId);
                var catalogs = CountRows(transaction, "catalog_imports", "location_id", locationId);

                ExecuteInTransaction(transaction,
                    "DELETE FROM enhancement_queue WHERE location_id=$id;", ("$id", locationId));
                ExecuteInTransaction(transaction,
                    "DELETE FROM pack_membership WHERE location_id=$id;", ("$id", locationId));
                ExecuteInTransaction(transaction,
                    "DELETE FROM installation_inventory WHERE location_id=$id;", ("$id", locationId));
                ExecuteInTransaction(transaction,
                    "DELETE FROM logical_location_path_membership WHERE location_id=$id;", ("$id", locationId));
                ExecuteInTransaction(transaction,
                    "DELETE FROM launcher_connections WHERE location_id=$id;", ("$id", locationId));
                ExecuteInTransaction(transaction,
                    "DELETE FROM catalog_imports WHERE location_id=$id;", ("$id", locationId));
                ExecuteInTransaction(transaction, "DELETE FROM locations WHERE id=$id;", ("$id", locationId));
                var cleanup = CleanupUnownedLogicalNodes(transaction);
                transaction.Commit();

                return new LocationRemovalSummary(
                    locationId, inventory, membership, queue, pack, launchers, catalogs,
                    cleanup.Selections, cleanup.Nodes, DateTimeOffset.UtcNow - started);
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        });
    }

    private int CountRows(SqliteTransaction transaction, string table, string column, string value)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT COUNT(*) FROM {table} WHERE {column}=$value;";
        command.Parameters.AddWithValue("$value", value);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public IReadOnlyList<ActiveDatPageRow> ActiveDatPage(string locationId, int offset, int limit)
    {
        if (offset < 0 || limit is < 1 or > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Use a non-negative offset and a page size from 1 to 1,000.");
        }
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT d.relative_path, d.byte_count, d.sha256, d.exists_on_disk
            FROM installation_inventory d
            JOIN locations l ON l.id=d.location_id AND l.table_fingerprint IS NOT NULL
            WHERE d.location_id=$location
            ORDER BY d.relative_path COLLATE NOCASE
            LIMIT $limit OFFSET $offset;
            """;
        command.Parameters.AddWithValue("$location", locationId);
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        using var reader = command.ExecuteReader();
        var rows = new List<ActiveDatPageRow>();
        while (reader.Read())
        {
            rows.Add(new ActiveDatPageRow(
                reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetInt64(1),
                reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetBoolean(3)));
        }
        return rows;
    }

    public FederatedOverlapReport OverlapReport()
    {
        var locations = Locations().Where(item => item.Enabled && item.TableFingerprint is not null).ToArray();
        var pairs = new List<LocationPairOverlap>();
        for (var leftIndex = 0; leftIndex < locations.Length; leftIndex++)
        {
            for (var rightIndex = leftIndex + 1; rightIndex < locations.Length; rightIndex++)
            {
                var left = locations[leftIndex];
                var right = locations[rightIndex];
                using var command = _connection.CreateCommand();
                command.CommandText = """
                    WITH left_rows AS (
                      SELECT relative_path, sha256 FROM installation_inventory WHERE location_id=$left
                    ), right_rows AS (
                      SELECT relative_path, sha256 FROM installation_inventory WHERE location_id=$right
                    )
                    SELECT
                      (SELECT COUNT(*) FROM left_rows l JOIN right_rows r USING(relative_path)),
                      (SELECT COUNT(*) FROM left_rows l JOIN right_rows r USING(relative_path)
                        WHERE l.sha256=r.sha256 AND l.sha256 IS NOT NULL),
                      (SELECT COUNT(*) FROM left_rows l JOIN right_rows r USING(relative_path)
                        WHERE l.sha256<>r.sha256 OR l.sha256 IS NULL OR r.sha256 IS NULL),
                      (SELECT COUNT(*) FROM left_rows l LEFT JOIN right_rows r USING(relative_path)
                        WHERE r.relative_path IS NULL),
                      (SELECT COUNT(*) FROM right_rows r LEFT JOIN left_rows l USING(relative_path)
                        WHERE l.relative_path IS NULL);
                    """;
                command.Parameters.AddWithValue("$left", left.Id);
                command.Parameters.AddWithValue("$right", right.Id);
                using var reader = command.ExecuteReader();
                reader.Read();
                pairs.Add(new LocationPairOverlap(
                    left.DisplayName, right.DisplayName, reader.GetInt32(0), reader.GetInt32(1),
                    reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4)));
            }
        }
        using var aggregate = _connection.CreateCommand();
        aggregate.CommandText = """
            WITH current_rows AS (
              SELECT d.relative_path, d.sha256, d.location_id
              FROM installation_inventory d JOIN locations l ON l.id=d.location_id
              WHERE l.enabled=1 AND l.table_fingerprint IS NOT NULL
            ), grouped AS (
              SELECT relative_path, COUNT(DISTINCT location_id) AS locations,
                     COUNT(DISTINCT sha256) AS hashes, COUNT(sha256) AS non_null_hashes
              FROM current_rows GROUP BY relative_path
            )
            SELECT COUNT(*),
                   SUM(CASE WHEN locations=$locations THEN 1 ELSE 0 END),
                   SUM(CASE WHEN locations=$locations AND hashes=1 AND non_null_hashes=$locations THEN 1 ELSE 0 END)
            FROM grouped;
            """;
        aggregate.Parameters.AddWithValue("$locations", locations.Length);
        using var aggregateReader = aggregate.ExecuteReader();
        aggregateReader.Read();
        return new FederatedOverlapReport(
            locations.Length,
            aggregateReader.IsDBNull(0) ? 0 : aggregateReader.GetInt32(0),
            aggregateReader.IsDBNull(1) ? 0 : aggregateReader.GetInt32(1),
            aggregateReader.IsDBNull(2) ? 0 : aggregateReader.GetInt32(2),
            pairs);
    }

    public async Task<LibraryObject> PutObjectAsync(string sourcePath, CancellationToken cancellationToken = default)
    {
        var source = Path.GetFullPath(sourcePath);
        var sha = await Task.Run(() => FileHash.Sha256(source), cancellationToken);
        var destination = Path.Combine(ObjectRoot, sha[..2], sha);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (!File.Exists(destination))
        {
            var temporary = destination + $".{Guid.NewGuid():N}.tmp";
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
                             1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             1024 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await input.CopyToAsync(output, cancellationToken);
                await output.FlushAsync(cancellationToken);
            }
            var copiedSha = await Task.Run(() => FileHash.Sha256(temporary));
            if (!copiedSha.Equals(sha, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(temporary);
                throw new InvalidDataException("The content-addressed object changed while it was copied.");
            }
            try
            {
                File.Move(temporary, destination);
                // The bytes were just hashed and matched, so record that here rather than making the
                // next pack build read the whole object again to learn the same thing.
                var stored = new FileInfo(destination);
                RecordVerifiedObjects([(sha, stored.Length, stored.LastWriteTimeUtc.Ticks)]);
            }
            catch (IOException) when (File.Exists(destination))
            {
                File.Delete(temporary);
            }
        }
        return new LibraryObject(sha, new FileInfo(destination).Length, destination);
    }

    /// <summary>
    /// Stores a cumulative-build output whose identity was established from final validated
    /// in-memory DAT bytes. The source is streamed once into the temporary object while the
    /// same buffers feed the SHA-256 digest; the temporary object is not reread.
    /// </summary>
    public async Task<VerifiedLibraryObject> PutObjectAsync(
        string sourcePath,
        string expectedSha256,
        CancellationToken cancellationToken = default)
    {
        var source = Path.GetFullPath(sourcePath);
        var expected = expectedSha256.Trim().ToLowerInvariant();
        if (expected.Length != 64 || !IsHexSha256(expected))
        {
            throw new InvalidDataException("The expected CAS object hash is not a SHA-256 value.");
        }

        var destination = Path.Combine(ObjectRoot, expected[..2], expected);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var existing = await VerifyExistingExpectedObjectAsync(destination, expected, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var temporary = destination + $".{Guid.NewGuid():N}.tmp";
        var published = false;
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long copiedBytes = 0;
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
                             1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             1024 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                var buffer = new byte[1024 * 1024];
                while (true)
                {
                    var read = await input.ReadAsync(buffer.AsMemory(), cancellationToken);
                    if (read == 0)
                    {
                        break;
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    hasher.AppendData(buffer.AsSpan(0, read));
                    copiedBytes += read;
                }

                await output.FlushAsync(cancellationToken);
            }

            var copiedSha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            if (!copiedSha.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    "Exact validation failed: the rebuilt DAT hash does not match its authoritative hash.");
            }

            try
            {
                File.Move(temporary, destination);
                published = true;
                var stored = new FileInfo(destination);
                if (stored.Length != copiedBytes)
                {
                    throw new IOException("The published CAS object size differs from the streamed output.");
                }

                RecordVerifiedObjects([(expected, stored.Length, stored.LastWriteTimeUtc.Ticks)]);
                return new VerifiedLibraryObject(
                    new LibraryObject(expected, stored.Length, destination),
                    new LibraryObjectVerification(true, false, stored.Length, stored.LastWriteTimeUtc.Ticks));
            }
            catch (IOException) when (File.Exists(destination))
            {
                // Another writer won the same content-addressed name. Establish trust in
                // that object before returning evidence to registration.
                return await VerifyExistingExpectedObjectAsync(destination, expected, cancellationToken)
                    ?? throw new InvalidDataException("The existing CAS object could not be verified.");
            }
        }
        finally
        {
            if (!published && File.Exists(temporary))
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    private async Task<VerifiedLibraryObject?> VerifyExistingExpectedObjectAsync(
        string destination,
        string expected,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(destination))
        {
            return null;
        }

        var info = new FileInfo(destination);
        var known = ReadVerifiedObjects();
        if (known.TryGetValue(expected, out var stamp) &&
            stamp.Bytes == info.Length && stamp.Mtime == info.LastWriteTimeUtc.Ticks)
        {
            return new VerifiedLibraryObject(
                new LibraryObject(expected, info.Length, destination),
                new LibraryObjectVerification(false, false, info.Length, info.LastWriteTimeUtc.Ticks));
        }

        var actual = await Task.Run(() => FileHash.Sha256(destination), cancellationToken);
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The existing CAS object does not match the authoritative hash.");
        }

        info.Refresh();
        RecordVerifiedObjects([(expected, info.Length, info.LastWriteTimeUtc.Ticks)]);
        return new VerifiedLibraryObject(
            new LibraryObject(expected, info.Length, destination),
            new LibraryObjectVerification(false, true, info.Length, info.LastWriteTimeUtc.Ticks));
    }

    private static bool IsHexSha256(string value)
    {
        foreach (var character in value)
        {
            if (!Uri.IsHexDigit(character))
            {
                return false;
            }
        }
        return true;
    }

    private sealed record CurrentInventoryRow(
        string FileIds, bool Exists, long? ByteCount, long? MtimeUtcTicks, string? Sha256)
    {
        public bool EqualsInventory(CandidateInventoryRow candidate) =>
            FileIds.Equals(candidate.FileIds, StringComparison.Ordinal) &&
            Exists == candidate.Exists && ByteCount == candidate.ByteCount &&
            MtimeUtcTicks == candidate.MtimeUtcTicks &&
            string.Equals(Sha256, candidate.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record CandidateInventoryRow(
        string RelativePath,
        string SourcePath,
        string FileIds,
        bool Exists,
        long? ByteCount,
        long? MtimeUtcTicks,
        string? Sha256);

    private static (long ByteCount, long MtimeUtcTicks)? ReadFileStamp(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : null;
    }

    private Dictionary<string, CurrentInventoryRow> ReadCurrentInventory(string locationId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT relative_path,file_ids,exists_on_disk,byte_count,mtime_utc_ticks,sha256
            FROM installation_inventory d WHERE d.location_id=$location;
            """;
        command.Parameters.AddWithValue("$location", locationId);
        using var reader = command.ExecuteReader();
        var rows = new Dictionary<string, CurrentInventoryRow>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            rows[reader.GetString(0)] = new CurrentInventoryRow(
                reader.GetString(1), reader.GetBoolean(2),
                reader.IsDBNull(3) ? null : reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetInt64(4),
                reader.IsDBNull(5) ? null : reader.GetString(5));
        }
        return rows;
    }

    private static string ComputeSourceFingerprint(IEnumerable<CandidateInventoryRow> rows)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.ASCII.GetBytes("texture-foundry-catalog-discovery-v3"));
        hash.AppendData([0]);
        foreach (var row in rows
                     .Where(item => item.Exists && item.Sha256 is not null)
                     .OrderBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(row.RelativePath.ToUpperInvariant()));
            hash.AppendData([0]);
            hash.AppendData(Encoding.ASCII.GetBytes(row.Sha256!.ToLowerInvariant()));
            hash.AppendData([0x0A]);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private void CreateCandidateInventoryTable(
        string tableName,
        IReadOnlyList<CandidateInventoryRow> rows,
        CancellationToken cancellationToken)
    {
        Execute($"""
            CREATE TEMP TABLE {tableName}(
              relative_path TEXT PRIMARY KEY COLLATE NOCASE,
              file_ids TEXT NOT NULL,
              exists_on_disk INTEGER NOT NULL,
              byte_count INTEGER NULL,
              mtime_utc_ticks INTEGER NULL,
              sha256 TEXT NULL);
            """);
        using var insert = _connection.CreateCommand();
        insert.CommandText = $"""
            INSERT INTO temp.{tableName}(
              relative_path,file_ids,exists_on_disk,byte_count,mtime_utc_ticks,sha256)
            VALUES($relative,$ids,$exists,$bytes,$mtime,$sha);
            """;
        foreach (var name in new[] { "$relative", "$ids", "$exists", "$bytes", "$mtime", "$sha" })
        {
            insert.Parameters.Add(new SqliteParameter(name, null));
        }
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            insert.Parameters["$relative"].Value = row.RelativePath;
            insert.Parameters["$ids"].Value = row.FileIds;
            insert.Parameters["$exists"].Value = row.Exists ? 1 : 0;
            insert.Parameters["$bytes"].Value = row.ByteCount is null ? DBNull.Value : row.ByteCount.Value;
            insert.Parameters["$mtime"].Value = row.MtimeUtcTicks is null ? DBNull.Value : row.MtimeUtcTicks.Value;
            insert.Parameters["$sha"].Value = row.Sha256 is null ? DBNull.Value : row.Sha256;
            insert.ExecuteNonQuery();
        }
    }

    private void DropCandidateInventoryTable(string tableName)
    {
        try
        {
            Execute($"DROP TABLE IF EXISTS temp.{tableName};");
        }
        catch (SqliteException)
        {
            // Temporary candidate state is non-authoritative and disappears with the connection.
        }
    }

    private void EnsureFilesystemNameIsUnique(string displayName, string? exceptLocationId)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        static string Finish(string value) => value.Trim().TrimEnd('.', ' ');
        string Sanitize(string value) => Finish(new string(value.Select(character =>
            invalid.Contains(character) ? '_' : character).ToArray()));
        var candidate = Sanitize(displayName);
        if (string.IsNullOrWhiteSpace(candidate))
        {
            throw new ArgumentException("The game location name is not usable as an overlay folder.", nameof(displayName));
        }
        if (Locations().Any(location => !location.Id.Equals(exceptLocationId, StringComparison.Ordinal) &&
                                        Sanitize(location.DisplayName).Equals(candidate, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                "Another game location already uses the same Windows-safe overlay name.");
        }
    }

    private (int Exact, int Divergent, int OnlyHere, int OnlyThere) CompareWithOtherLocations(
        string locationId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            WITH here AS (
              SELECT relative_path, sha256 FROM installation_inventory WHERE location_id=$location
            ), other AS (
              SELECT DISTINCT d.relative_path, d.sha256
              FROM installation_inventory d JOIN locations l ON l.id=d.location_id
              WHERE l.id<>$location AND l.enabled=1 AND l.table_fingerprint IS NOT NULL
            )
            SELECT
              (SELECT COUNT(*) FROM here h JOIN other o USING(relative_path) WHERE h.sha256=o.sha256 AND h.sha256 IS NOT NULL),
              (SELECT COUNT(*) FROM here h JOIN other o USING(relative_path) WHERE h.sha256<>o.sha256 OR h.sha256 IS NULL OR o.sha256 IS NULL),
              (SELECT COUNT(*) FROM here h LEFT JOIN other o USING(relative_path) WHERE o.relative_path IS NULL),
              (SELECT COUNT(*) FROM other o LEFT JOIN here h USING(relative_path) WHERE h.relative_path IS NULL);
            """;
        command.Parameters.AddWithValue("$location", locationId);
        using var reader = command.ExecuteReader();
        reader.Read();
        return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3));
    }

    private void InitializeSchema()
        => InitializeSchemaV7(_connection);

    internal static void InitializeSchemaV7(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS schema_info(version INTEGER NOT NULL);
            INSERT INTO schema_info(version) SELECT 7 WHERE NOT EXISTS(SELECT 1 FROM schema_info);
            CREATE TABLE IF NOT EXISTS locations(
              id TEXT PRIMARY KEY, display_name TEXT NOT NULL COLLATE NOCASE UNIQUE,
              game_root TEXT NOT NULL COLLATE NOCASE UNIQUE, enabled INTEGER NOT NULL DEFAULT 1,
              table_fingerprint TEXT NULL, source_fingerprint TEXT NULL,
              last_reconciled_at_utc TEXT NULL, updated_at_utc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS launcher_connections(
              id TEXT PRIMARY KEY, location_id TEXT NOT NULL REFERENCES locations(id) ON DELETE CASCADE,
              kind TEXT NOT NULL, launcher_root TEXT NOT NULL COLLATE NOCASE,
              config_relative_path TEXT NOT NULL DEFAULT '', enabled INTEGER NOT NULL DEFAULT 1,
              updated_at_utc TEXT NOT NULL,
              UNIQUE(location_id,kind,launcher_root,config_relative_path));
            CREATE TABLE IF NOT EXISTS installation_inventory(
              location_id TEXT NOT NULL REFERENCES locations(id) ON DELETE CASCADE,
              relative_path TEXT NOT NULL COLLATE NOCASE,
              file_ids TEXT NOT NULL, exists_on_disk INTEGER NOT NULL,
              byte_count INTEGER NULL, mtime_utc_ticks INTEGER NULL, sha256 TEXT NULL,
              PRIMARY KEY(location_id, relative_path));
            CREATE INDEX IF NOT EXISTS ix_installation_inventory_hash
              ON installation_inventory(sha256,location_id);
            CREATE INDEX IF NOT EXISTS ix_installation_inventory_path_hash
              ON installation_inventory(relative_path,sha256,location_id);
            CREATE TABLE IF NOT EXISTS logical_nodes(
              id TEXT PRIMARY KEY, parent_id TEXT NULL REFERENCES logical_nodes(id), kind TEXT NOT NULL,
              label TEXT NOT NULL, sort_key TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_logical_nodes_parent ON logical_nodes(parent_id);
            CREATE TABLE IF NOT EXISTS logical_membership(
              node_id TEXT NOT NULL REFERENCES logical_nodes(id), source_dat_sha256 TEXT NOT NULL,
              PRIMARY KEY(node_id, source_dat_sha256));
            CREATE TABLE IF NOT EXISTS logical_path_membership(
              node_id TEXT NOT NULL REFERENCES logical_nodes(id), relative_path TEXT NOT NULL COLLATE NOCASE,
              PRIMARY KEY(node_id, relative_path));
            CREATE INDEX IF NOT EXISTS ix_logical_path_membership_path
              ON logical_path_membership(relative_path);
            CREATE TABLE IF NOT EXISTS logical_location_path_membership(
              node_id TEXT NOT NULL REFERENCES logical_nodes(id),
              location_id TEXT NOT NULL REFERENCES locations(id) ON DELETE CASCADE,
              relative_path TEXT NOT NULL COLLATE NOCASE,
              policy_mode TEXT NOT NULL DEFAULT 'default',
              PRIMARY KEY(node_id,location_id,relative_path));
            CREATE INDEX IF NOT EXISTS ix_logical_location_path_membership_path
              ON logical_location_path_membership(location_id,relative_path);
            CREATE TABLE IF NOT EXISTS pack_excluded_paths(
              relative_path TEXT PRIMARY KEY COLLATE NOCASE, reason TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS selections(
              node_id TEXT PRIMARY KEY REFERENCES logical_nodes(id), selected INTEGER NOT NULL,
              updated_at_utc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS enhanced_objects(
              object_key TEXT PRIMARY KEY, source_payload_sha256 TEXT NOT NULL, recipe_id TEXT NOT NULL,
              provenance_json TEXT NOT NULL, object_sha256 TEXT NOT NULL, byte_count INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS built_dat_variants(
              variant_key TEXT PRIMARY KEY, source_dat_sha256 TEXT NOT NULL, provenance_json TEXT NOT NULL,
              object_sha256 TEXT NOT NULL, validation_schema INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS preferred_built_variants(
              source_dat_sha256 TEXT PRIMARY KEY, variant_key TEXT NOT NULL
                REFERENCES built_dat_variants(variant_key));
            CREATE TABLE IF NOT EXISTS active_built_recipes(
              source_dat_sha256 TEXT PRIMARY KEY, recipe_id TEXT NOT NULL,
              policy_mode TEXT NOT NULL DEFAULT 'default', variant_key TEXT NOT NULL
                REFERENCES built_dat_variants(variant_key));
            CREATE TABLE IF NOT EXISTS enhancement_queue(
              source_dat_sha256 TEXT NOT NULL, recipe_id TEXT NOT NULL,
              relative_path TEXT NOT NULL COLLATE NOCASE, location_id TEXT NOT NULL REFERENCES locations(id),
              source_path TEXT NOT NULL, state TEXT NOT NULL, error TEXT NULL,
              policy_mode TEXT NOT NULL DEFAULT 'default',
              scan_policy_json TEXT NULL, scan_policy_sha256 TEXT NULL, updated_at_utc TEXT NOT NULL,
              PRIMARY KEY(source_dat_sha256, recipe_id));
            CREATE INDEX IF NOT EXISTS ix_enhancement_queue_state
              ON enhancement_queue(recipe_id,state,relative_path);
            CREATE TABLE IF NOT EXISTS library_settings(
              key TEXT PRIMARY KEY, value TEXT NOT NULL, updated_at_utc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS catalog_imports(
              location_id TEXT PRIMARY KEY REFERENCES locations(id) ON DELETE CASCADE,
              source_fingerprint TEXT NOT NULL, catalog_path TEXT NOT NULL,
              imported_at_utc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS legacy_imports(
              project_id TEXT PRIMARY KEY, imported_at_utc TEXT NOT NULL, report_json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS legacy_checkpoints(
              project_id TEXT NOT NULL, entry_id TEXT NOT NULL, relative_path TEXT NOT NULL COLLATE NOCASE,
              source_dat_sha256 TEXT NOT NULL, recipe_id TEXT NOT NULL, report_sha256 TEXT NOT NULL,
              imported_at_utc TEXT NOT NULL, PRIMARY KEY(project_id, entry_id));
            CREATE TABLE IF NOT EXISTS legacy_custom_membership(
              project_id TEXT NOT NULL, relative_path TEXT NOT NULL COLLATE NOCASE,
              source_dat_sha256 TEXT NOT NULL, label TEXT NOT NULL,
              PRIMARY KEY(project_id, relative_path));
            CREATE TABLE IF NOT EXISTS pack_generations(
              id TEXT PRIMARY KEY, status TEXT NOT NULL, created_at_utc TEXT NOT NULL,
              promoted_at_utc TEXT NULL);
            CREATE TABLE IF NOT EXISTS pack_membership(
              generation_id TEXT NOT NULL REFERENCES pack_generations(id), view_name TEXT NOT NULL,
              location_id TEXT NULL, relative_path TEXT NOT NULL COLLATE NOCASE, object_sha256 TEXT NOT NULL,
              PRIMARY KEY(generation_id, view_name, relative_path));
            CREATE TABLE IF NOT EXISTS verified_objects(
              object_sha256 TEXT PRIMARY KEY, byte_count INTEGER NOT NULL,
              mtime_utc_ticks INTEGER NOT NULL, verified_at_utc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS telemetry(
              id INTEGER PRIMARY KEY AUTOINCREMENT, report_version INTEGER NOT NULL, stage TEXT NOT NULL,
              started_at_utc TEXT NOT NULL, elapsed_ms REAL NOT NULL, details_json TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
    }

    private void EnsureSchemaVersionCanOpen()
    {
        if (!TableExists("schema_info"))
        {
            return;
        }
        using var versionCommand = _connection.CreateCommand();
        versionCommand.CommandText = "SELECT version FROM schema_info LIMIT 1;";
        var existingVersion = Convert.ToInt32(
            versionCommand.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        if (existingVersion != SchemaVersion)
        {
            throw new InvalidDataException(
                $"Texture library schema {existingVersion} requires the dedicated version-{SchemaVersion} migration.");
        }
    }

    private bool TableExists(string tableName)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name;";
        command.Parameters.AddWithValue("$name", tableName);
        return command.ExecuteScalar() is not null;
    }

    private bool ColumnExists(string tableName, string columnName)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({tableName});";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetString(1).Equals(columnName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private void ImportLegacyAshitaConnections()
    {
        foreach (var location in Locations())
        {
            if (!XipivotInstaller.TryLocatePivotIni(location.GameRoot, out var pivotIni))
            {
                continue;
            }
            var pivotDirectory = Directory.GetParent(pivotIni);
            var configDirectory = pivotDirectory?.Parent;
            var launcherRoot = configDirectory?.Parent?.FullName;
            if (launcherRoot is null || !File.Exists(Path.Combine(launcherRoot, "Ashita.dll")) ||
                !File.Exists(Path.Combine(launcherRoot, "Ashita-cli.exe")))
            {
                continue;
            }
            var relative = Path.GetRelativePath(launcherRoot, pivotIni);
            AddLauncherConnection(location.Id, LauncherKind.Ashita, launcherRoot, relative);
        }
    }

    private void Execute(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private void ExecuteSerializedWrite(Action action, CancellationToken cancellationToken = default) =>
        LibraryDatabaseWriteCoordinator.Execute(DatabasePath, action, cancellationToken);

    private T ExecuteSerializedWrite<T>(Func<T> action, CancellationToken cancellationToken = default) =>
        LibraryDatabaseWriteCoordinator.Execute(DatabasePath, action, cancellationToken);

    private IDisposable AcquireSerializedWrite(CancellationToken cancellationToken = default) =>
        LibraryDatabaseWriteCoordinator.Acquire(DatabasePath, cancellationToken);

    private SqliteTransaction BeginSerializedWrite(CancellationToken cancellationToken = default) =>
        ExecuteSerializedWrite(
            () => _connection.BeginTransaction(deferred: false), cancellationToken);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _connection.Dispose();
        _disposed = true;
        GC.SuppressFinalize(this);
    }
}
