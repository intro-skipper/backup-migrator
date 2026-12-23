using Jellyfin.Plugin.BackupMigrator.Configuration;
using Jellyfin.Plugin.BackupMigrator.Migration;
using Jellyfin.Server.Implementations.SystemBackupService;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.SystemBackupService;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.BackupMigrator.Services;

/// <summary>A request to back up the server and migrate the backup.</summary>
public sealed class MigrationRequest
{
    public PathMapping[] Mappings { get; set; } = [];

    public string TargetPathSeparator { get; set; } = Path.DirectorySeparatorChar.ToString();

    public bool ResetEncodingSettings { get; set; } = true;

    public bool ResetNetworkSettings { get; set; }

    public bool IncludeMetadata { get; set; } = true;

    public bool IncludeSubtitles { get; set; } = true;

    public bool IncludeTrickplay { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether the Intro Skipper plugin's databases are added.</summary>
    public bool IncludeIntroSkipper { get; set; } = true;
}

/// <summary>The state of the current or last migration.</summary>
public sealed class MigrationStatus
{
    /// <summary>Gets the state: Idle, Running, Succeeded, Failed or Cancelled.</summary>
    public required string State { get; init; }

    /// <summary>Gets the ID of the run that the log belongs to.</summary>
    public required string RunId { get; init; }

    /// <summary>Gets a value indicating whether the current run was asked to stop.</summary>
    public required bool CancelRequested { get; init; }

    /// <summary>Gets the log lines from the requested index on.</summary>
    public required IReadOnlyList<string> Log { get; init; }

    /// <summary>Gets the index to ask for next time.</summary>
    public required int NextIndex { get; init; }

    /// <summary>Gets the file name of the migrated backup, once there is one.</summary>
    public string? OutputFile { get; init; }

    /// <summary>Gets the error of a failed run.</summary>
    public string? Error { get; init; }
}

/// <summary>Why a request was refused.</summary>
/// <param name="Message">The reason, for the user.</param>
/// <param name="IsConflict">
/// Whether the request itself is fine, but does not fit the server's current state.
/// </param>
public sealed record RunnerError(string Message, bool IsConflict);

/// <summary>
/// Runs one migration at a time in the background: creates a full system
/// backup, migrates it into a new backup, and can restore that into this server.
/// </summary>
public sealed class MigrationRunner : IMigrationLog
{
    private const string NoBackup = "There is no migrated backup to restore.";

    private readonly IBackupService _backupService;
    private readonly ILibraryManager _libraryManager;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly IApplicationPaths _paths;
    private readonly ILogger<MigrationRunner> _logger;
    private readonly Lock _lock = new();
    private readonly List<string> _log = [];
    private string _state = "Idle";
    private string _runId = NewRunId();
    private CancellationTokenSource? _cancellation;
    private MigratedBackup? _output;
    private string? _error;

    public MigrationRunner(
        IBackupService backupService,
        ILibraryManager libraryManager,
        IHostApplicationLifetime lifetime,
        IApplicationPaths paths,
        ILogger<MigrationRunner> logger)
    {
        _backupService = backupService;
        _libraryManager = libraryManager;
        _lifetime = lifetime;
        _paths = paths;
        _logger = logger;

        // Offer the result of a run from before the last restart.
        if (Plugin.Instance?.Configuration is { } config && File.Exists(config.LastOutputPath))
        {
            _state = "Succeeded";
            _output = new(
                config.LastOutputPath,
                config.LastOutputMappings.Select(m => new PathMapping(m.From, m.To)).ToArray(),
                config.LastOutputSeparator);
            _log.Add($"Last migrated backup: {_output.Path}");
        }
    }

    /// <summary>
    /// Returns the folder a backup is unpacked into. It is not in the cache folder:
    /// Jellyfin's daily cleanup deletes files older than 30 days there, and
    /// unpacked files keep their dates.
    /// </summary>
    public static string GetWorkDir(IApplicationPaths paths) => Path.Combine(paths.DataPath, "backup-migrator");

    /// <summary>Returns the state and the log from an index on.</summary>
    /// <param name="since">The first log line to return.</param>
    /// <param name="runId">The run that index belongs to; for another run the whole log is returned.</param>
    public MigrationStatus GetStatus(int since, string? runId = null)
    {
        lock (_lock)
        {
            if (runId is not null && runId != _runId)
            {
                since = 0;
            }

            since = Math.Clamp(since, 0, _log.Count);
            return new MigrationStatus
            {
                State = _state,
                RunId = _runId,
                CancelRequested = _state == "Running" && _cancellation is { IsCancellationRequested: true },
                Log = _log.GetRange(since, _log.Count - since),
                NextIndex = _log.Count,
                OutputFile = _output is null ? null : Path.GetFileName(_output.Path),
                Error = _error,
            };
        }
    }

    /// <summary>
    /// Gets the migrated backup of the last successful run, if it still exists. A
    /// cancelled run keeps the one from before.
    /// </summary>
    public string? GetOutputPath() => GetOutput()?.Path;

    private MigratedBackup? GetOutput()
    {
        lock (_lock)
        {
            return _state != "Running" && _output is not null && File.Exists(_output.Path) ? _output : null;
        }
    }

    /// <summary>Starts a migration; returns an error when it cannot start.</summary>
    public RunnerError? Start(MigrationRequest request)
    {
        // JSON can hold null where the types do not allow it.
        if (request.Mappings is null || request.Mappings.Any(m => m is null || m.From is null || m.To is null))
        {
            return new("Every mapping needs a source and a target.", IsConflict: false);
        }

        var settings = new MigrationSettings
        {
            Mappings = request.Mappings.Select(m => new PathMapping(m.From.Trim(), m.To.Trim())).ToArray(),
            TargetPathSeparator = request.TargetPathSeparator,
            ResetEncodingSettings = request.ResetEncodingSettings,
            ResetNetworkSettings = request.ResetNetworkSettings,
            ExcludedItemData = new (bool Included, string Name)[]
                {
                    (request.IncludeMetadata, "metadata"),
                    (request.IncludeSubtitles, "subtitles"),
                    (request.IncludeTrickplay, "trickplay images"),
                    (request.IncludeIntroSkipper || IntroSkipperData.GetSize(_paths.DataPath) == 0, "Intro Skipper data"),
                }
                .Where(d => !d.Included)
                .Select(d => d.Name)
                .ToArray(),
            IntroSkipperDataPath = request.IncludeIntroSkipper ? _paths.DataPath : null,
        };
        if (settings.Validate() is { } error)
        {
            return new(error, IsConflict: false);
        }

        CancellationToken cancellationToken;
        MigratedBackup? previousOutput;
        lock (_lock)
        {
            if (_state == "Running")
            {
                return new("A migration is already running.", IsConflict: true);
            }

            // Jellyfin refuses to create a backup then; say so before the run starts.
            if (_libraryManager.IsScanRunning)
            {
                return new("A library scan is running. Try again when it has finished.", IsConflict: true);
            }

            _cancellation?.Dispose();
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);
            cancellationToken = _cancellation.Token;
            _runId = NewRunId();
            _state = "Running";
            _log.Clear();
            previousOutput = _output;
            _output = null;
            _error = null;
        }

        SaveSettings(c =>
        {
            c.Mappings = request.Mappings.Select(m => new SavedMapping { From = m.From, To = m.To }).ToArray();
            c.TargetPathSeparator = request.TargetPathSeparator;
        });
        _ = Task.Run(() => RunAsync(settings, request, previousOutput, cancellationToken), CancellationToken.None);
        return null;
    }

    /// <summary>Asks the current run to stop. A backup that Jellyfin is creating finishes first.</summary>
    public RunnerError? Cancel()
    {
        lock (_lock)
        {
            if (_state != "Running" || _cancellation is null)
            {
                return new("No migration is running.", IsConflict: true);
            }

            if (_cancellation.IsCancellationRequested)
            {
                return null;
            }

            _log.Add("Cancelling.");
            _cancellation.Cancel();
        }

        return null;
    }

    /// <summary>
    /// Returns why the migrated backup cannot be restored into this server, or null.
    /// This is not part of the status, because looking for a folder on a network
    /// share that cannot be reached takes many seconds.
    /// </summary>
    public string? GetRestoreProblem() => GetOutput() is { } output ? output.FindProblemHere(_paths) : NoBackup;

    /// <summary>Restores the migrated backup into this server and restarts it.</summary>
    public RunnerError? RestoreHere()
    {
        var output = GetOutput();
        if (output is null)
        {
            return new(NoBackup, IsConflict: true);
        }

        if (output.FindProblemHere(_paths) is { } problem)
        {
            return new(problem, IsConflict: true);
        }

        Info($"Restoring {Path.GetFileName(output.Path)} and restarting the server.");
        _backupService.ScheduleRestoreAndRestartServer(output.Path);

        // The folders move now; offering the same mappings again could move them twice.
        SaveSettings(c => c.Mappings = []);
        return null;
    }

    public void Info(string message)
    {
        _logger.LogInformation("{Message}", message);
        Append(message);
    }

    public void Warn(string message)
    {
        _logger.LogWarning("{Message}", message);
        Append("Warning: " + message);
    }

    private async Task RunAsync(
        MigrationSettings settings,
        MigrationRequest request,
        MigratedBackup? previousOutput,
        CancellationToken cancellationToken)
    {
        MigratedBackup? output = null;
        string? error = null;
        string state;
        try
        {
            var path = await MigrateAsync(settings, request, cancellationToken).ConfigureAwait(false);
            output = new(path, settings.Mappings, settings.TargetPathSeparator);
            state = "Succeeded";

            // Before the cleanup, which can take a while: the server may stop during it.
            SaveSettings(c =>
            {
                c.LastOutputPath = output.Path;
                c.LastOutputMappings = output.Mappings.Select(m => new SavedMapping { From = m.From, To = m.To }).ToArray();
                c.LastOutputSeparator = output.Separator;
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Info("Migration cancelled. A backup that was already created is kept.");
            state = "Cancelled";
            if (previousOutput is not null && File.Exists(previousOutput.Path))
            {
                output = previousOutput;
                Info($"The earlier migrated backup is still available: {previousOutput.Path}");
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Backup migration failed");
            Append("Migration failed: " + e.Message);
            error = e.Message;
            state = "Failed";
        }

        // Clean up before the state allows the next run, which uses the same folder.
        DeleteWorkDir();
        lock (_lock)
        {
            _output = output;
            _error = error;
            _state = state;
        }
    }

    private async Task<string> MigrateAsync(MigrationSettings settings, MigrationRequest request, CancellationToken cancellationToken)
    {
        Info("Creating a full system backup. This can take a while.");
        var manifest = await _backupService.CreateBackupAsync(new BackupOptionsDto
        {
            Database = true,
            Metadata = request.IncludeMetadata,
            Subtitles = request.IncludeSubtitles,
            Trickplay = request.IncludeTrickplay,
        }).ConfigureAwait(false);
        Info($"Backup created: {manifest.Path}");
        cancellationToken.ThrowIfCancellationRequested();

        var backupDir = Path.GetDirectoryName(manifest.Path)!;
        var added = request.IncludeIntroSkipper ? IntroSkipperData.GetSize(_paths.DataPath) : 0;
        if (DiskSpace.Check(manifest.Path, _paths.DataPath, backupDir, added, DiskSpace.GetDisk) is { } problem)
        {
            throw new IOException(problem);
        }

        // Jellyfin lists only the backup folder itself, so nobody restores the
        // migrated backup from there by mistake.
        var output = Path.Combine(backupDir, "migrated", Path.GetFileNameWithoutExtension(manifest.Path) + "-migrated.zip");
        new MigrationEngine(settings, this).Run(manifest.Path, GetWorkDir(_paths), output, cancellationToken);
        return output;
    }

    private void DeleteWorkDir()
    {
        var workDir = GetWorkDir(_paths);
        try
        {
            if (Directory.Exists(workDir))
            {
                Directory.Delete(workDir, true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "Could not remove the working folder {WorkDir}", workDir);
        }
    }

    private static string NewRunId() => Guid.NewGuid().ToString("N");

    private void Append(string line)
    {
        lock (_lock)
        {
            _log.Add(line);
        }
    }

    // The settings are only a convenience, so a failure to save them must not
    // stop a run.
    private void SaveSettings(Action<PluginConfiguration> change)
    {
        if (Plugin.Instance is not { } plugin)
        {
            return;
        }

        try
        {
            change(plugin.Configuration);
            plugin.SaveConfiguration();
        }
        catch (Exception e)
        {
            Warn($"Could not save the plugin settings: {e.Message}");
        }
    }
}
