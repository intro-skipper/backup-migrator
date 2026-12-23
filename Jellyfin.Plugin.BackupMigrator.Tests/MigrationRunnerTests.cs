using System.IO.Compression;
using System.Reflection;
using Jellyfin.Plugin.BackupMigrator.Migration;
using Jellyfin.Plugin.BackupMigrator.Services;
using Jellyfin.Server.Implementations.SystemBackupService;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.SystemBackupService;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.BackupMigrator.Tests;

public class MigrationRunnerTests
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private TaskCompletionSource _backupMayFinish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stopping = new();
    private readonly MigrationRunner _runner;
    private readonly ManualResetEventSlim _pathsMayAnswer = new(true);
    private bool _scanRunning;
    private bool _restored;

    public MigrationRunnerTests()
    {
        _runner = new MigrationRunner(
            Fake<IBackupService>(("CreateBackupAsync", () => CreateBackup()), ("ScheduleRestoreAndRestartServer", () => _restored = true)),
            Fake<ILibraryManager>(("get_IsScanRunning", () => _scanRunning)),
            Fake<IHostApplicationLifetime>(("get_ApplicationStopping", () => _stopping.Token)),
            Fake<IApplicationPaths>(
                ("get_DataPath", () => _dir),
                ("get_ProgramDataPath", () =>
                {
                    _pathsMayAnswer.Wait();
                    return Path.Combine(_dir, "server");
                }),
                ("get_ConfigurationDirectoryPath", () => Path.Combine(_dir, "server", "config"))),
            NullLogger<MigrationRunner>.Instance);
    }

    [Fact]
    public async Task RunsAndReportsEachRunSeparately()
    {
        var idle = _runner.GetStatus(0);
        Assert.Equal("Idle", idle.State);
        Assert.Null(_runner.Start(Request()));
        Assert.True(_runner.Start(Request())!.IsConflict);
        _backupMayFinish.SetResult();
        var first = await Finish();
        Assert.Equal("Succeeded", first.State);
        Assert.NotNull(_runner.GetOutputPath());
        Assert.False(Directory.Exists(Path.Combine(_dir, "backup-migrator")));

        // Same run: only new lines. After another run started: its whole log.
        Assert.Empty(_runner.GetStatus(first.NextIndex, first.RunId).Log);
        Assert.Null(_runner.Start(Request()));
        await Finish();
        var second = _runner.GetStatus(first.NextIndex, first.RunId);
        Assert.NotEqual(first.RunId, second.RunId);
        Assert.Equal(second.NextIndex, second.Log.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopsWhenCancelledOrShuttingDown(bool shutdown)
    {
        Assert.True(_runner.Cancel()!.IsConflict);
        Assert.Null(_runner.Start(Request()));
        if (shutdown)
        {
            await _stopping.CancelAsync();
        }
        else
        {
            Assert.Null(_runner.Cancel());
            Assert.Null(_runner.Cancel()); // asking twice is fine
        }

        Assert.True(_runner.GetStatus(0).CancelRequested);
        _backupMayFinish.SetResult();
        var status = await Finish();

        Assert.Equal("Cancelled", status.State);
        Assert.False(status.CancelRequested);
        Assert.Null(status.Error);
        Assert.Null(_runner.GetOutputPath());
        Assert.True((await _runner.RestoreHereAsync(status.OutputId))!.IsConflict);
        Assert.Equal(["backup.zip"], Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName));
    }

    [Fact]
    public async Task CancellingKeepsTheEarlierMigratedBackup()
    {
        _backupMayFinish.SetResult();
        Assert.Null(_runner.Start(Request()));
        await Finish();
        var earlier = _runner.GetOutputPath();
        Assert.NotNull(earlier);

        _backupMayFinish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Null(_runner.Start(Request()));
        Assert.Null(_runner.GetOutputPath());
        Assert.Null(_runner.Cancel());
        _backupMayFinish.SetResult();
        var status = await Finish();

        Assert.Equal("Cancelled", status.State);
        Assert.Equal(earlier, _runner.GetOutputPath());
        Assert.Equal(Path.GetFileName(earlier), status.OutputFile);
        Assert.Contains(status.Log, l => l.Contains(earlier, StringComparison.Ordinal));
    }

    // "~" is the test's folder, which exists.
    [Theory]
    [InlineData("/old", "~", true, null)]
    [InlineData("~/server", "~/server/", true, null)]
    // Another install: its data directory exists here, but is not this server's.
    [InlineData("~/server", "~", true, "data directory")]
    [InlineData("~/server/config", "~", true, "config directory")]
    [InlineData("/old", "~/missing", true, "do not exist")]
    [InlineData("/old", "~", false, "paths")]
    public async Task RestoresOnlyBackupsForThisServer(string from, string to, bool ownSeparator, string? problem)
    {
        string Expand(string p) => p.Replace("~", _dir, StringComparison.Ordinal).Replace('/', Path.DirectorySeparatorChar);
        var separator = ownSeparator == OperatingSystem.IsWindows() ? "\\" : "/";
        _backupMayFinish.SetResult();
        Assert.Null(_runner.Start(new()
        {
            Mappings = [new(from.StartsWith('~') ? Expand(from) : from, ownSeparator ? Expand(to) : separator == "/" ? "/x" : @"C:\x")],
            TargetPathSeparator = separator,
        }));
        var status = await Finish();
        Assert.Equal("Succeeded", status.State);

        // Jellyfin lists every backup in the folder itself.
        Assert.Equal(["backup.zip"], Directory.GetFiles(_dir, "*.zip").Select(Path.GetFileName));
        Assert.Equal(Path.Combine(_dir, "migrated", "backup-migrated.zip"), _runner.GetOutputPath());

        var found = await _runner.CheckRestoreAsync(out _);
        var refused = await _runner.RestoreHereAsync(status.OutputId);
        Assert.Equal(problem is null, _restored);
        Assert.Equal(found, refused?.Message);
        if (problem is null)
        {
            Assert.Null(refused);
        }
        else
        {
            Assert.True(refused!.IsConflict);
            Assert.Contains(problem, refused.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RestoresOnlyTheBackupThatWasShown()
    {
        MigrationRequest Good() => new()
        {
            Mappings = [new("/old", _dir)],
            TargetPathSeparator = Path.DirectorySeparatorChar.ToString(),
        };
        _backupMayFinish.SetResult();
        Assert.Null(_runner.Start(Good()));
        var first = await Finish();
        Assert.Equal(_dir, Assert.Single(first.OutputMappings!).To);
        Assert.Null(_runner.Start(Good()));
        var second = await Finish();

        // Both have the same file name here, as two backups within one second would.
        Assert.Equal(first.OutputFile, second.OutputFile);
        Assert.True((await _runner.RestoreHereAsync(first.OutputId))!.IsConflict);
        Assert.True((await _runner.RestoreHereAsync(null))!.IsConflict);
        Assert.False(_restored);
        Assert.Null(_runner.GetOutputPath(first.OutputId));
        Assert.NotNull(_runner.GetOutputPath(second.OutputId));
        Assert.Null(await _runner.RestoreHereAsync(second.OutputId));
        Assert.True(_restored);
    }

    [Fact]
    public async Task ChecksOnlyOnceAtATime()
    {
        _backupMayFinish.SetResult();
        Assert.Null(_runner.Start(new() { Mappings = [new("/old", _dir)], TargetPathSeparator = Path.DirectorySeparatorChar.ToString() }));
        await Finish();

        _pathsMayAnswer.Reset();
        var first = _runner.CheckRestoreAsync(out var firstJoined);
        var second = _runner.CheckRestoreAsync(out var secondJoined);
        _pathsMayAnswer.Set();
        Assert.False(firstJoined);
        Assert.True(secondJoined);
        Assert.Same(first, second);
        Assert.Null(await first);
        await _runner.CheckRestoreAsync(out var thirdJoined);
        Assert.False(thirdJoined);
    }

    [Fact]
    public void TextFromTheDatabaseCannotForgeLogLines()
    {
        _runner.Warn("No mapping for path: /x\r\nMigration complete.\u2028y" + new string('z', 5000));
        var line = Assert.Single(_runner.GetStatus(0).Log);
        Assert.Contains("/x  Migration complete. y", line, StringComparison.Ordinal);
        Assert.True(line.Length < 1100);
    }

    [Fact]
    public void RefusesABackupWithUnknownTarget()
        => Assert.Contains(
            "earlier version",
            new MigratedBackup("x.zip", [], string.Empty).FindProblemHere(Fake<IApplicationPaths>()),
            StringComparison.Ordinal);

    [Fact]
    public void CancellingWhilePackingLeavesNoPartialBackup()
    {
        var work = Path.Combine(_dir, "work");
        Directory.CreateDirectory(Path.Combine(work, "config"));
        File.WriteAllText(Path.Combine(work, "config", "a.xml"), "<a />");
        Assert.Throws<OperationCanceledException>(
            () => BackupArchive.Create(work, Path.Combine(_dir, "out.zip"), [], new CancellationToken(true)));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void RefusesDuringLibraryScan()
    {
        _scanRunning = true;
        Assert.True(_runner.Start(Request())!.IsConflict);
        Assert.Equal("Idle", _runner.GetStatus(0).State);
    }

    [Fact]
    public void RefusesIncompleteRequests()
    {
        MigrationRequest[] requests =
        [
            new() { Mappings = null! },
            new() { Mappings = [null!] },
            new() { Mappings = [new(null!, "/b")] },
            new() { Mappings = [new("/a", null!)] },
        ];
        Assert.All(requests, r => Assert.False(_runner.Start(r)!.IsConflict));
    }

    [Theory]
    // The backup below needs 1000 bytes plus one disk block unpacked, and 1000 bytes packed.
    [InlineData("a", 6096, "a", 6096, true)]
    [InlineData("a", 6095, "a", 6095, false)]
    [InlineData("a", 5096, "b", 1000, true)]
    [InlineData("a", 5095, "b", 1000, false)]
    [InlineData("a", 5096, "b", 999, false)]
    // Two disks of the same size: different free space tells them apart.
    [InlineData("a", 5096, "a", 1_000_000_000, true)]
    [InlineData(null, 0, null, 0, true)]
    public void ChecksDiskSpace(string? workDisk, long workFree, string? outputDisk, long outputFree, bool enough)
    {
        var zipPath = Path.Combine(_dir, "in.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            using var stream = zip.CreateEntry("x", CompressionLevel.NoCompression).Open();
            stream.Write(new byte[1000]);
        }

        var message = DiskSpace.Check(
            zipPath,
            "work",
            "out",
            0,
            folder => folder == "work" ? Disk(workDisk, workFree) : Disk(outputDisk, outputFree));
        Assert.Equal(enough, message is null);

        static DiskInfo? Disk(string? name, long free) => name is null ? null : new(name, DiskSpace.Reserve + free);
    }

    [Fact]
    public void FindsTheDiskOfAFolder() => Assert.True(DiskSpace.GetDisk(_dir)!.Free > 0);

    private static MigrationRequest Request() => new() { Mappings = [new("/a", "/b")], TargetPathSeparator = "/" };

    private async Task<MigrationStatus> Finish()
    {
        for (var i = 0; i < 500 && _runner.GetStatus(0).State == "Running"; i++)
        {
            await Task.Delay(10);
        }

        return _runner.GetStatus(0);
    }

    private async Task<BackupManifestDto> CreateBackup()
    {
        await _backupMayFinish.Task;
        var path = Path.Combine(_dir, "backup.zip");
        File.Delete(path);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            writer.Write("{}");
        }

        return new BackupManifestDto
        {
            Path = path,
            ServerVersion = new Version(12, 4),
            BackupEngineVersion = new Version(0, 2),
            DateCreated = DateTimeOffset.UtcNow,
            Options = new BackupOptionsDto(),
        };
    }

    internal static T Fake<T>(params (string Method, Func<object?> Result)[] methods)
        where T : class
    {
        var proxy = DispatchProxy.Create<T, FakeProxy>();
        ((FakeProxy)(object)proxy).Methods = methods.ToDictionary(m => m.Method, m => m.Result);
        return proxy;
    }

    public class FakeProxy : DispatchProxy
    {
        public Dictionary<string, Func<object?>> Methods { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Methods.TryGetValue(targetMethod!.Name, out var result)
                ? result()
                : throw new NotSupportedException(targetMethod.Name);
    }
}
