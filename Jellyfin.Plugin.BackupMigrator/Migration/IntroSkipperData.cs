using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.BackupMigrator.Migration;

/// <summary>
/// Adds the Intro Skipper plugin's databases to a backup. Jellyfin does not back
/// them up, but its restore puts back everything in the archive's Data folder.
/// </summary>
internal static partial class IntroSkipperData
{
    /// <summary>The plugin's folder in Jellyfin's data folder.</summary>
    public const string FolderName = "introskipper";

    // The segments with the user's edits, and the results of the audio and video
    // analysis, which takes long to repeat. The older introskipper.db is only read
    // once, to fill the first one.
    private static readonly string[] _fileNames = ["introskipper-v2.db", "introskipper-cache.db"];

    /// <summary>
    /// Returns the size of the databases below a data folder, or 0 when one of them
    /// is missing: then they are neither offered nor copied.
    /// </summary>
    public static long GetSize(string dataPath)
        => FindMissing(dataPath) is null ? Find(dataPath).Sum(f => GetLength(f) + GetLength(f + "-wal")) : 0;

    /// <summary>Copies the databases, which may be in use, into the unpacked backup.</summary>
    public static void Copy(string dataPath, string workDir, IMigrationLog log, CancellationToken cancellationToken)
    {
        if (FindMissing(dataPath) is { } missing)
        {
            if (Find(dataPath).Any())
            {
                log.Warn($"Intro Skipper data is not in this backup, because {missing} does not exist.");
            }

            return;
        }

        var target = Path.Combine(workDir, "data", FolderName);
        foreach (var file in Find(dataPath))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(target);
            var copy = Path.Combine(target, Path.GetFileName(file));
            try
            {
                // SQLite's own backup includes what is still in the write-ahead log.
                using var from = Open(file, SqliteOpenMode.ReadOnly);
                using var to = Open(copy, SqliteOpenMode.ReadWriteCreate);
                from.BackupDatabase(to);

                // The backup holds a single file, so it must not need a log beside it.
                Execute(to, "PRAGMA journal_mode=DELETE");
            }
            catch (SqliteException e)
            {
                throw Unusable(file, e);
            }

            log.Info($"Added Intro Skipper's {Path.GetFileName(file)}.");
        }
    }

    /// <summary>Replaces the item and season IDs in the copied databases.</summary>
    /// <param name="workDir">The unpacked backup.</param>
    /// <param name="ids">The old → new IDs in "D" format.</param>
    /// <param name="log">Receives progress messages.</param>
    /// <param name="cancellationToken">Stops between tables.</param>
    public static void UpdateIds(string workDir, IReadOnlyDictionary<string, string> ids, IMigrationLog log, CancellationToken cancellationToken)
    {
        foreach (var file in Find(Path.Combine(workDir, "data")))
        {
            try
            {
                UpdateFile(file, ids, log, cancellationToken);
            }
            catch (SqliteException e)
            {
                // Copying a database does not check its content.
                throw Unusable(file, e);
            }
        }
    }

    /// <summary>
    /// Adds an empty write-ahead log to each copied database. A restore deletes no
    /// files, so a log that a crash left on the target would be applied to the
    /// restored database; this one replaces it. Call it last: opening a database
    /// removes the file.
    /// </summary>
    public static void AddEmptyLogs(string workDir)
    {
        foreach (var file in Find(Path.Combine(workDir, "data")))
        {
            File.WriteAllBytes(file + "-wal", []);
        }
    }

    /// <summary>
    /// Closes databases that Intro Skipper left open. Jellyfin restarts inside the
    /// same process, and a restore replaces only the database files: an open file
    /// would stop it on Windows, and an old write-ahead log would damage the
    /// restored database.
    /// </summary>
    /// <param name="dataPath">Jellyfin's data folder.</param>
    /// <param name="timeout">How long to wait for work that is still using a database.</param>
    /// <returns>Whether all databases are closed.</returns>
    public static bool PrepareForRestore(string dataPath, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in Find(dataPath).Where(f => File.Exists(f + "-wal")))
            {
                // Closing the last connection writes the log into the database and deletes it.
                using var db = Open(file, SqliteOpenMode.ReadWrite);
                Execute(db, "PRAGMA schema_version");
            }

            // A log that is still there belongs to a connection in use.
            if (!Find(dataPath).Any(f => File.Exists(f + "-wal")))
            {
                return true;
            }

            if (clock.Elapsed >= timeout)
            {
                return false;
            }

            Thread.Sleep(200);
        }
    }

    private static void UpdateFile(string file, IReadOnlyDictionary<string, string> ids, IMigrationLog log, CancellationToken cancellationToken)
    {
        using var db = Open(file, SqliteOpenMode.ReadWrite);

        // A failure discards the copy, so it needs no rollback journal.
        Execute(db, "PRAGMA journal_mode=OFF");
        Execute(db, "PRAGMA synchronous=OFF");
        using var transaction = db.BeginTransaction();
        FillIdMap(db, ids);

        // When one item's new ID is another item's old ID (two libraries
        // swapped), a direct update would break unique keys half way.
        var overlap = Scalar(db, "SELECT EXISTS (SELECT 1 FROM IdMap WHERE NewId IN (SELECT OldId FROM IdMap))") != 0;
        var changed = 0;
        foreach (var (table, column) in ReadTextColumns(db))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (column.EndsWith("Ids", StringComparison.Ordinal))
            {
                changed += UpdateIdLists(db, table, column, ids);
            }
            else if (column.EndsWith("ItemId", StringComparison.Ordinal) || column.EndsWith("SeasonId", StringComparison.Ordinal))
            {
                changed += UpdateColumn(db, Quote(table), Quote(column), overlap);
            }
        }

        Execute(db, "DROP TABLE IdMap");
        transaction.Commit();
        log.Info($"Updated {changed} row(s) in Intro Skipper's {Path.GetFileName(file)}.");
    }

    // SQLite deletes the write-ahead log at any time.
    private static long GetLength(string file)
    {
        try
        {
            return new FileInfo(file).Length;
        }
        catch (FileNotFoundException)
        {
            return 0;
        }
    }

    private static IOException Unusable(string file, SqliteException e)
        => new(
            $"Cannot use Intro Skipper's database {Path.GetFileName(file)}: {e.Message} Migrate without Intro Skipper data to leave it out.",
            e);

    private static string? FindMissing(string dataPath)
        => _fileNames.FirstOrDefault(n => !File.Exists(Path.Combine(dataPath, FolderName, n)));

    private static IEnumerable<string> Find(string dataPath)
        => _fileNames.Select(n => Path.Combine(dataPath, FolderName, n)).Where(File.Exists);

    private static SqliteConnection Open(string file, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = mode, Pooling = false }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    // Entity Framework stores IDs as upper-case text.
    private static void FillIdMap(SqliteConnection db, IReadOnlyDictionary<string, string> ids)
    {
        Execute(db, "CREATE TEMP TABLE IdMap (OldId TEXT PRIMARY KEY, NewId TEXT NOT NULL UNIQUE) WITHOUT ROWID");
        using var insert = db.CreateCommand();
        insert.CommandText = "INSERT INTO IdMap VALUES ($old, $new)";
        var oldId = insert.Parameters.Add("$old", SqliteType.Text);
        var newId = insert.Parameters.Add("$new", SqliteType.Text);
        foreach (var (from, to) in ids)
        {
            oldId.Value = from.ToUpperInvariant();
            newId.Value = to.ToUpperInvariant();
            insert.ExecuteNonQuery();
        }
    }

    // Found by name, so tables added by a later version are covered too.
    private static List<(string Table, string Column)> ReadTextColumns(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText =
            "SELECT t.name, c.name FROM sqlite_schema t JOIN pragma_table_info(t.name) c WHERE t.type = 'table' AND c.type = 'TEXT'";
        using var reader = command.ExecuteReader();
        var columns = new List<(string Table, string Column)>();
        while (reader.Read())
        {
            columns.Add((reader.GetString(0), reader.GetString(1)));
        }

        return columns;
    }

    private static int UpdateColumn(SqliteConnection db, string table, string column, bool overlap)
    {
        // Rows that already have a new ID are left over from when the media was at
        // that path before: every new ID belongs to one item, which is moved here.
        Execute(db, $"DELETE FROM {table} WHERE {column} IN (SELECT NewId FROM IdMap) AND {column} NOT IN (SELECT OldId FROM IdMap)");
        var mark = overlap ? "'~' || " : string.Empty;
        var changed = Execute(
            db,
            $"UPDATE {table} SET {column} = {mark}(SELECT NewId FROM IdMap WHERE OldId = {column}) WHERE {column} IN (SELECT OldId FROM IdMap)");
        if (overlap)
        {
            Execute(db, $"UPDATE {table} SET {column} = substr({column}, 2) WHERE {column} LIKE '~%'");
        }

        return changed;
    }

    // A JSON array of IDs.
    private static int UpdateIdLists(SqliteConnection db, string table, string column, IReadOnlyDictionary<string, string> ids)
    {
        var updates = new List<(string Old, string New)>();
        using (var select = db.CreateCommand())
        {
            select.CommandText = $"SELECT DISTINCT {Quote(column)} FROM {Quote(table)} WHERE {Quote(column)} IS NOT NULL";
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                var value = reader.GetString(0);
                var updated = GuidPattern().Replace(value, m => ids.TryGetValue(m.Value.ToLowerInvariant(), out var id)
                    ? char.IsAsciiLetterLower(m.Value.FirstOrDefault(char.IsAsciiLetter)) ? id : id.ToUpperInvariant()
                    : m.Value);
                if (updated != value)
                {
                    updates.Add((value, updated));
                }
            }
        }

        // Another row can hold as its old list what this one gets as its new list,
        // so mark the new ones until all are written.
        var changed = 0;
        foreach (var (old, updated) in updates)
        {
            using var update = db.CreateCommand();
            update.CommandText = $"UPDATE {Quote(table)} SET {Quote(column)} = '~' || $new WHERE {Quote(column)} = $old";
            update.Parameters.AddWithValue("$new", updated);
            update.Parameters.AddWithValue("$old", old);
            changed += update.ExecuteNonQuery();
        }

        Execute(db, $"UPDATE {Quote(table)} SET {Quote(column)} = substr({Quote(column)}, 2) WHERE {Quote(column)} LIKE '~%'");
        return changed;
    }

    private static string Quote(string name) => $"\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static int Execute(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    [GeneratedRegex("[0-9A-Fa-f]{8}(-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}")]
    private static partial Regex GuidPattern();
}
