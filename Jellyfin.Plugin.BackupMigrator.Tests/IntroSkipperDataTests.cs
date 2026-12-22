using Jellyfin.Plugin.BackupMigrator.Migration;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Jellyfin.Plugin.BackupMigrator.Tests;

public sealed class IntroSkipperDataTests : IDisposable
{
    private const string A = "0a000000-0000-0000-0000-00000000000a";
    private const string B = "0b000000-0000-0000-0000-00000000000b";
    private const string C = "0c000000-0000-0000-0000-00000000000c";

    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly string _data;
    private readonly string _work;

    public IntroSkipperDataTests()
    {
        _data = Path.Combine(_dir, "live");
        _work = Path.Combine(_dir, "work");
        Directory.CreateDirectory(Path.Combine(_data, "introskipper"));

        // Both databases must exist; most tests only fill one of them.
        foreach (var name in new[] { "introskipper-v2.db", "introskipper-cache.db" })
        {
            using var db = Open(Path.Combine(_data, "introskipper", name));
            Run(db, "CREATE TABLE Other (X INTEGER)");
        }
    }

    private string LiveCache => Path.Combine(_data, "introskipper", "introskipper-cache.db");

    private string CopiedCache => Path.Combine(_work, "data", "introskipper", "introskipper-cache.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    [Fact]
    public void CopiesADatabaseThatIsInUse()
    {
        // The open connection keeps the rows in the write-ahead log.
        using var live = CreateCache(LiveCache, A);
        Assert.True(File.Exists(LiveCache + "-wal"));
        Assert.True(IntroSkipperData.GetSize(_data) > new FileInfo(LiveCache).Length);

        IntroSkipperData.Copy(_data, _work, NullLog.Instance, CancellationToken.None);
        Update((A, B));

        Assert.Equal([B], Read(CopiedCache, "SELECT ItemId FROM DetectionCache"));
        Assert.Equal(["introskipper-cache.db", "introskipper-v2.db"], Directory.GetFiles(Path.GetDirectoryName(CopiedCache)!).Select(Path.GetFileName).Order());
        Assert.Equal([A], Read(LiveCache, "SELECT ItemId FROM DetectionCache"));
    }

    [Fact]
    public void SwapsIds()
    {
        CreateCache(LiveCache, A, B).Dispose();
        IntroSkipperData.Copy(_data, _work, NullLog.Instance, CancellationToken.None);
        Update((A, B), (B, A));
        Assert.Equal([B, A], Read(CopiedCache, "SELECT ItemId FROM DetectionCache ORDER BY Id"));
    }

    [Fact]
    public void ReplacesRowsLeftOverFromAnEarlierMove()
    {
        CreateCache(LiveCache, A, B, C).Dispose();
        IntroSkipperData.Copy(_data, _work, NullLog.Instance, CancellationToken.None);
        Update((A, B));

        // Row 2 is the leftover; row 1 belongs to the item that gets the ID.
        Assert.Equal(["1" + B, "3" + C], Read(CopiedCache, "SELECT Id || ItemId FROM DetectionCache ORDER BY Id"));
    }

    [Fact]
    public void UpdatesSeasonsAndIdLists()
    {
        var file = Path.Combine(_data, "introskipper", "introskipper-v2.db");
        using (var db = Open(file))
        {
            Run(db, "CREATE TABLE SeasonStates (SeasonId TEXT NOT NULL, Type INTEGER NOT NULL, SettledReanalysisEpisodeIds TEXT NOT NULL, PRIMARY KEY (SeasonId, Type))");
            Run(db, "CREATE TABLE Segments (Id TEXT PRIMARY KEY, ItemId TEXT NOT NULL)");
            Run(db, $"INSERT INTO SeasonStates VALUES ('{A.ToUpperInvariant()}', 0, '[\"{B.ToUpperInvariant()}\",\"{C.ToUpperInvariant()}\"]'), ('{A.ToUpperInvariant()}', 1, '[]')");
            Run(db, $"INSERT INTO Segments VALUES ('{A.ToUpperInvariant()}', '{B.ToUpperInvariant()}')");
        }

        IntroSkipperData.Copy(_data, _work, NullLog.Instance, CancellationToken.None);
        const string NewA = "0d000000-0000-0000-0000-00000000000d";
        const string NewB = "0e000000-0000-0000-0000-00000000000e";
        Update((A, NewA), (B, NewB));

        var copy = Path.Combine(_work, "data", "introskipper", "introskipper-v2.db");
        Assert.Equal([$"{NewA}0[\"{NewB}\",\"{C}\"]", $"{NewA}1[]"], Read(copy, "SELECT SeasonId || Type || SettledReanalysisEpisodeIds FROM SeasonStates ORDER BY Type"));

        // A segment's own ID is not an item ID.
        Assert.Equal([A + NewB], Read(copy, "SELECT Id || ItemId FROM Segments"));
    }

    [Theory]
    [InlineData("introskipper-v2.db")]
    [InlineData("introskipper-cache.db")]
    public void NeedsBothDatabases(string missing)
    {
        Assert.True(IntroSkipperData.GetSize(_data) > 0);
        File.Delete(Path.Combine(_data, "introskipper", missing));
        Assert.Equal(0, IntroSkipperData.GetSize(_data));

        IntroSkipperData.Copy(_data, _work, NullLog.Instance, CancellationToken.None);
        Assert.False(Directory.Exists(_work));
    }

    [Fact]
    public void ReportsADamagedDatabase()
    {
        File.WriteAllText(LiveCache, new string('x', 5000));
        var e = Assert.Throws<IOException>(() => IntroSkipperData.Copy(_data, _work, NullLog.Instance, CancellationToken.None));
        Assert.Contains("without Intro Skipper data", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DoesNothingWithoutIntroSkipper()
    {
        Assert.Equal(0, IntroSkipperData.GetSize(_dir));
        IntroSkipperData.Copy(_dir, _work, NullLog.Instance, CancellationToken.None);
        Update((A, B));
        Assert.True(IntroSkipperData.PrepareForRestore(_dir, TimeSpan.Zero));
        Assert.False(Directory.Exists(_work));
    }

    [Fact]
    public void ClosesDatabasesBeforeARestore()
    {
        // As Entity Framework leaves it: the connection is back in the pool but open.
        using (var db = new SqliteConnection($"Data Source={LiveCache}"))
        {
            db.Open();
            Run(db, "PRAGMA journal_mode=WAL");
            Run(db, "CREATE TABLE T (X)");
        }

        Assert.True(IntroSkipperData.PrepareForRestore(_data, TimeSpan.Zero));
        Assert.False(File.Exists(LiveCache + "-wal"));
        File.Open(LiveCache, FileMode.Create, FileAccess.Write, FileShare.None).Dispose();
    }

    [Fact]
    public async Task WaitsForADatabaseThatIsStillInUse()
    {
        var live = CreateCache(LiveCache, A);
        Assert.False(IntroSkipperData.PrepareForRestore(_data, TimeSpan.Zero));

        var prepare = Task.Run(() => IntroSkipperData.PrepareForRestore(_data, TimeSpan.FromSeconds(30)));
        await Task.Delay(500);
        Assert.False(prepare.IsCompleted);
        live.Dispose();
        Assert.True(await prepare);
        Assert.Equal([A], Read(LiveCache, "SELECT ItemId FROM DetectionCache"));
    }

    [Fact]
    public void ReplacesALogThatACrashLeftOnTheTarget()
    {
        CreateCache(LiveCache, A).Dispose();
        IntroSkipperData.Copy(_data, _work, NullLog.Instance, CancellationToken.None);
        Update((A, B));
        IntroSkipperData.AddEmptyLogs(_work);

        // Files copied from a database in use look like those after a crash.
        var target = Path.Combine(_dir, "target.db");
        using (CreateCache(LiveCache + "2", A, C))
        {
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
            {
                using var from = new FileStream(LiveCache + "2" + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var to = File.Create(target + suffix);
                from.CopyTo(to);
            }
        }

        // Without the empty log, the old one takes over the restored database.
        File.Copy(CopiedCache, target, true);
        File.Copy(target, target + "x");
        File.Copy(target + "-wal", target + "x-wal");
        Assert.Equal([A, C], Read(target + "x", "SELECT ItemId FROM DetectionCache ORDER BY Id"));

        File.Copy(CopiedCache + "-wal", target + "-wal", true);
        Assert.Equal([B], Read(target, "SELECT ItemId FROM DetectionCache"));
        Assert.Equal(["ok"], Read(target, "PRAGMA integrity_check"));
    }

    [Fact]
    public void ReportsDamageThatTheCopyDoesNotNotice()
    {
        CreateCache(LiveCache, A).Dispose();
        using (var file = File.OpenWrite(LiveCache))
        {
            // Everything after the first page, which holds the table definitions.
            file.Position = 4096;
            file.Write(Enumerable.Repeat((byte)0xEE, (int)file.Length - 4096).ToArray());
        }

        IntroSkipperData.Copy(_data, _work, NullLog.Instance, CancellationToken.None);
        var e = Assert.Throws<IOException>(() => Update((A, B)));
        Assert.Contains("without Intro Skipper data", e.Message, StringComparison.Ordinal);
    }

    private void Update(params (string Old, string New)[] ids)
        => IntroSkipperData.UpdateIds(_work, ids.ToDictionary(i => i.Old, i => i.New), NullLog.Instance, CancellationToken.None);

    private static SqliteConnection Open(string file)
    {
        var db = new SqliteConnection($"Data Source={file};Pooling=False");
        db.Open();
        return db;
    }

    private static SqliteConnection CreateCache(string file, params string[] items)
    {
        var db = Open(file);
        Run(db, "PRAGMA journal_mode=WAL");
        Run(db, "CREATE TABLE DetectionCache (Id INTEGER PRIMARY KEY, ItemId TEXT NOT NULL, Mode INTEGER NOT NULL, Data BLOB NOT NULL)");
        Run(db, "CREATE UNIQUE INDEX IX ON DetectionCache (ItemId, Mode)");
        foreach (var item in items)
        {
            Run(db, $"INSERT INTO DetectionCache (ItemId, Mode, Data) VALUES ('{item.ToUpperInvariant()}', 0, x'00')");
        }

        return db;
    }

    private static void Run(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // In lower case, to compare with the constants.
    private static List<string> Read(string file, string sql)
    {
        using var db = Open(file);
        using var command = db.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add(reader.GetString(0).ToLowerInvariant());
        }

        return rows;
    }

    private sealed class NullLog : IMigrationLog
    {
        public static readonly NullLog Instance = new();

        public void Info(string message)
        {
        }

        public void Warn(string message)
        {
        }
    }
}
