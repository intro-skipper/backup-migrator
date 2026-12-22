using Jellyfin.Plugin.BackupMigrator.Configuration;
using Jellyfin.Plugin.BackupMigrator.Migration;
using Jellyfin.Server.Implementations.SystemBackupService;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.SystemBackupService;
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
}

/// <summary>The state of the current or last migration.</summary>
public sealed class MigrationStatus
{
    /// <summary>Gets the state: Idle, Running, Succeeded or Failed.</summary>
    public required string State { get; init; }

    /// <summary>Gets the log lines from the requested index on.</summary>
    public required IReadOnlyList<string> Log { get; init; }

    /// <summary>Gets the index to ask for next time.</summary>
    public required int NextIndex { get; init; }

    /// <summary>Gets the file name of the migrated backup, once there is one.</summary>
    public string? OutputFile { get; init; }

    /// <summary>Gets the error of a failed run.</summary>
    public string? Error { get; init; }
}

/// <summary>
/// Runs one migration at a time in the background: creates a full system
/// backup, migrates it into a new backup next to it, and can restore that into
/// this server.
/// </summary>
public sealed class MigrationRunner : IMigrationLog
{
    private readonly IBackupService _backupService;
    private readonly IApplicationPaths _paths;
    private readonly ILogger<MigrationRunner> _logger;
    private readonly Lock _lock = new();
    private readonly List<string> _log = [];
    private string _state = "Idle";
    private string? _outputPath;
    private string? _error;

    public MigrationRunner(IBackupService backupService, IApplicationPaths paths, ILogger<MigrationRunner> logger)
    {
        _backupService = backupService;
        _paths = paths;
        _logger = logger;

        // Offer the result of a run from before the last restart.
        var last = Plugin.Instance?.Configuration.LastOutputPath;
        if (!string.IsNullOrEmpty(last) && File.Exists(last))
        {
            _state = "Succeeded";
            _outputPath = last;
            _log.Add($"Last migrated backup: {last}");
        }
    }

    /// <summary>
    /// Returns the folder a backup is unpacked into. It is not in the cache folder:
    /// Jellyfin's daily cleanup deletes files older than 30 days there, and
    /// unpacked files keep their dates.
    /// </summary>
    public static string GetWorkDir(IApplicationPaths paths) => Path.Combine(paths.DataPath, "backup-migrator");

    public MigrationStatus GetStatus(int since)
    {
        lock (_lock)
        {
            since = Math.Clamp(since, 0, _log.Count);
            return new MigrationStatus
            {
                State = _state,
                Log = _log.GetRange(since, _log.Count - since),
                NextIndex = _log.Count,
                OutputFile = _outputPath is null ? null : Path.GetFileName(_outputPath),
                Error = _error,
            };
        }
    }

    /// <summary>Gets the migrated backup of the last successful run, if it still exists.</summary>
    public string? GetOutputPath()
    {
        lock (_lock)
        {
            return _state == "Succeeded" && _outputPath is not null && File.Exists(_outputPath) ? _outputPath : null;
        }
    }

    /// <summary>Starts a migration; returns an error message when it cannot start.</summary>
    public string? Start(MigrationRequest request)
    {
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
                }
                .Where(d => !d.Included)
                .Select(d => d.Name)
                .ToArray(),
        };
        if (settings.Validate() is { } error)
        {
            return error;
        }

        lock (_lock)
        {
            if (_state == "Running")
            {
                return "A migration is already running.";
            }

            _state = "Running";
            _log.Clear();
            _outputPath = null;
            _error = null;
        }

        SaveSettings(c =>
        {
            c.Mappings = request.Mappings.Select(m => new SavedMapping { From = m.From, To = m.To }).ToArray();
            c.TargetPathSeparator = request.TargetPathSeparator;
        });
        _ = Task.Run(() => RunAsync(settings, request));
        return null;
    }

    /// <summary>Restores the migrated backup into this server and restarts it.</summary>
    public string? RestoreHere()
    {
        var output = GetOutputPath();
        if (output is null)
        {
            return "There is no migrated backup to restore.";
        }

        Info($"Restoring {Path.GetFileName(output)} and restarting the server.");
        _backupService.ScheduleRestoreAndRestartServer(output);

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

    private async Task RunAsync(MigrationSettings settings, MigrationRequest request)
    {
        var workDir = GetWorkDir(_paths);
        try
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

            var output = Path.Combine(
                Path.GetDirectoryName(manifest.Path)!,
                Path.GetFileNameWithoutExtension(manifest.Path) + "-migrated.zip");
            new MigrationEngine(settings, this).Run(manifest.Path, workDir, output, CancellationToken.None);

            lock (_lock)
            {
                _outputPath = output;
                _state = "Succeeded";
            }

            SaveSettings(c => c.LastOutputPath = output);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Backup migration failed");
            Append("Migration failed: " + e.Message);
            lock (_lock)
            {
                _error = e.Message;
                _state = "Failed";
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(workDir))
                {
                    Directory.Delete(workDir, true);
                }
            }
            catch (IOException e)
            {
                _logger.LogWarning(e, "Could not remove the working folder {WorkDir}", workDir);
            }
        }
    }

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
