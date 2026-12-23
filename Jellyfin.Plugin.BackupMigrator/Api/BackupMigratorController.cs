using System.Net.Mime;
using Jellyfin.Plugin.BackupMigrator.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.LiveTv;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.BackupMigrator.Api;

/// <summary>Whether the migrated backup can be restored into this server.</summary>
/// <param name="Problem">Why it cannot, or null.</param>
public sealed record RestoreCheckDto(string? Problem);

/// <summary>Library folders and saved settings for pre-filling the mapping table.</summary>
public sealed class SuggestionsDto
{
    /// <summary>Gets this server's data, config, cache and log directories.</summary>
    public required IReadOnlyList<ServerFolderDto> ServerFolders { get; init; }

    /// <summary>Gets a guess at how this server was installed.</summary>
    public required string CurrentInstall { get; init; }

    /// <summary>Gets the default directories of the known install types.</summary>
    public required IReadOnlyList<InstallLayout> InstallLayouts { get; init; }

    /// <summary>Gets every library folder.</summary>
    public required IReadOnlyList<LibraryFolderDto> Libraries { get; init; }

    /// <summary>
    /// Gets the metadata and recording folders that lie outside the server and
    /// library folders.
    /// </summary>
    public required IReadOnlyList<string> OtherFolders { get; init; }

    /// <summary>Gets a value indicating whether this server has data of the Intro Skipper plugin.</summary>
    public required bool HasIntroSkipperData { get; init; }

    /// <summary>Gets the mappings from the last run.</summary>
    public required IReadOnlyList<Migration.PathMapping> SavedMappings { get; init; }

    /// <summary>Gets the separator from the last run.</summary>
    public required string TargetPathSeparator { get; init; }
}

/// <summary>One of the directories the server was started with.</summary>
/// <param name="Name">What the directory holds.</param>
/// <param name="EnvironmentVariable">The variable that sets it on the target.</param>
/// <param name="Path">The directory in use.</param>
public sealed record ServerFolderDto(string Name, string EnvironmentVariable, string Path);

/// <summary>One folder of a library.</summary>
/// <param name="Library">The library name.</param>
/// <param name="Path">The folder.</param>
public sealed record LibraryFolderDto(string Library, string Path);

/// <summary>API for the plugin page. Administrators only.</summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("BackupMigrator")]
[Produces(MediaTypeNames.Application.Json)]
public class BackupMigratorController : ControllerBase
{
    private readonly MigrationRunner _runner;
    private readonly ILibraryManager _libraryManager;
    private readonly IServerApplicationPaths _paths;
    private readonly IServerConfigurationManager _config;

    public BackupMigratorController(MigrationRunner runner, ILibraryManager libraryManager, IServerApplicationPaths paths, IServerConfigurationManager config)
    {
        _runner = runner;
        _libraryManager = libraryManager;
        _paths = paths;
        _config = config;
    }

    /// <summary>Returns the paths to offer as mapping sources.</summary>
    [HttpGet("Suggestions")]
    public ActionResult<SuggestionsDto> GetSuggestions()
    {
        var libraries = _libraryManager.GetVirtualFolders()
            .SelectMany(f => (f.Locations ?? []).Select(l => new LibraryFolderDto(f.Name, l)))
            .ToList();

        // The directories in use, however they were set: command line, environment
        // variable, system.xml (cache) or default. They are listed even when nested,
        // because the target may keep them apart (Docker: /config/config, Debian:
        // /etc/jellyfin).
        ServerFolderDto[] serverFolders =
        [
            new("Data", "JELLYFIN_DATA_DIR", _paths.ProgramDataPath),
            new("Config", "JELLYFIN_CONFIG_DIR", _paths.ConfigurationDirectoryPath),
            new("Cache", "JELLYFIN_CACHE_DIR", _paths.CachePath),
            new("Log", "JELLYFIN_LOG_DIR", _paths.LogDirectoryPath),
        ];
        var liveTv = _config.GetConfiguration("livetv") as LiveTvOptions;
        var otherFolders = Migration.PathUtil.Uncovered(
            [
                _paths.InternalMetadataPath,
                liveTv?.RecordingPath,
                liveTv?.MovieRecordingPath,
                liveTv?.SeriesRecordingPath,
            ],
            libraries.Select(l => l.Path).Concat(serverFolders.Select(f => f.Path)));
        var config = Plugin.Instance?.Configuration;
        return new SuggestionsDto
        {
            ServerFolders = serverFolders,
            CurrentInstall = InstallLayout.GuessCurrent(_paths.ProgramDataPath, _paths.ConfigurationDirectoryPath),
            InstallLayouts = InstallLayout.All,
            Libraries = libraries,
            OtherFolders = otherFolders,
            HasIntroSkipperData = Migration.IntroSkipperData.GetSize(_paths.DataPath) > 0,
            SavedMappings = config?.Mappings.Select(m => new Migration.PathMapping(m.From, m.To)).ToList() ?? [],
            TargetPathSeparator = config?.TargetPathSeparator ?? Path.DirectorySeparatorChar.ToString(),
        };
    }

    /// <summary>Returns the state and the log lines from <paramref name="since"/> on.</summary>
    /// <param name="since">The first log line to return.</param>
    /// <param name="runId">The RunId that <paramref name="since"/> came with; the whole log is returned when another run has started.</param>
    [HttpGet("Status")]
    public ActionResult<MigrationStatus> GetStatus([FromQuery] int since = 0, [FromQuery] string? runId = null)
        => _runner.GetStatus(since, runId);

    /// <summary>Backs up the server and migrates the backup in the background.</summary>
    [HttpPost("Start")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult Start([FromBody] MigrationRequest request) => ToResult(_runner.Start(request));

    /// <summary>Asks the running migration to stop.</summary>
    [HttpPost("Cancel")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult Cancel() => ToResult(_runner.Cancel());

    /// <summary>
    /// Returns whether the migrated backup can be restored into this server. This can
    /// take many seconds when it needs folders on a network share.
    /// </summary>
    [HttpGet("RestoreCheck")]
    public ActionResult<RestoreCheckDto> CheckRestore() => new RestoreCheckDto(_runner.GetRestoreProblem());

    /// <summary>Restores the migrated backup into this server and restarts it.</summary>
    [HttpPost("Restore")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult Restore() => ToResult(_runner.RestoreHere());

    /// <summary>Downloads the migrated backup.</summary>
    [HttpGet("Download")]
    [Produces("application/zip")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult Download()
    {
        var output = _runner.GetOutputPath();
        if (output is null)
        {
            return NotFound();
        }

        return PhysicalFile(output, "application/zip", Path.GetFileName(output), enableRangeProcessing: true);
    }

    private ActionResult ToResult(RunnerError? error)
        => error is null ? Accepted() : error.IsConflict ? Conflict(error.Message) : BadRequest(error.Message);
}
