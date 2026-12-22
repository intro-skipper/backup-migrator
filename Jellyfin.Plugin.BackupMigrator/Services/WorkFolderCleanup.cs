using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.BackupMigrator.Services;

/// <summary>
/// Deletes the working folder of a migration that was cut off by a server stop.
/// It holds an unpacked copy of the database.
/// </summary>
public sealed class WorkFolderCleanup : IHostedService
{
    private readonly IApplicationPaths _paths;
    private readonly ILogger<WorkFolderCleanup> _logger;

    public WorkFolderCleanup(IApplicationPaths paths, ILogger<WorkFolderCleanup> logger)
    {
        _paths = paths;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var workDir = MigrationRunner.GetWorkDir(_paths);
        try
        {
            if (Directory.Exists(workDir))
            {
                Directory.Delete(workDir, true);
                _logger.LogInformation("Removed the working folder of an interrupted migration: {WorkDir}", workDir);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "Could not remove the working folder {WorkDir}", workDir);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
