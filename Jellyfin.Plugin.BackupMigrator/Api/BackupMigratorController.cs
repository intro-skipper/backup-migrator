using System.Net.Mime;
using Jellyfin.Plugin.BackupMigrator.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.BackupMigrator.Api;

/// <summary>Library folders and saved settings for pre-filling the mapping table.</summary>
public sealed class SuggestionsDto
{
    /// <summary>Gets this server's data directory (ProgramDataPath).</summary>
    public required string ProgramDataPath { get; init; }

    /// <summary>Gets every library folder.</summary>
    public required IReadOnlyList<LibraryFolderDto> Libraries { get; init; }

    /// <summary>Gets the mappings from the last run.</summary>
    public required IReadOnlyList<Migration.PathMapping> SavedMappings { get; init; }

    /// <summary>Gets the separator from the last run.</summary>
    public required string TargetPathSeparator { get; init; }
}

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
    private readonly IApplicationPaths _paths;

    public BackupMigratorController(MigrationRunner runner, ILibraryManager libraryManager, IApplicationPaths paths)
    {
        _runner = runner;
        _libraryManager = libraryManager;
        _paths = paths;
    }

    /// <summary>Returns the paths to offer as mapping sources.</summary>
    [HttpGet("Suggestions")]
    public ActionResult<SuggestionsDto> GetSuggestions()
    {
        var libraries = _libraryManager.GetVirtualFolders()
            .SelectMany(f => (f.Locations ?? []).Select(l => new LibraryFolderDto(f.Name, l)))
            .ToList();
        var config = Plugin.Instance?.Configuration;
        return new SuggestionsDto
        {
            ProgramDataPath = _paths.ProgramDataPath,
            Libraries = libraries,
            SavedMappings = config?.Mappings.Select(m => new Migration.PathMapping(m.From, m.To)).ToList() ?? [],
            TargetPathSeparator = config?.TargetPathSeparator ?? "/",
        };
    }

    /// <summary>Returns the state and the log lines from <paramref name="since"/> on.</summary>
    [HttpGet("Status")]
    public ActionResult<MigrationStatus> GetStatus([FromQuery] int since = 0) => _runner.GetStatus(since);

    /// <summary>Backs up the server and migrates the backup in the background.</summary>
    [HttpPost("Start")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult Start([FromBody] MigrationRequest request)
    {
        var error = _runner.Start(request);
        return error is null ? Accepted() : BadRequest(error);
    }

    /// <summary>Restores the migrated backup into this server and restarts it.</summary>
    [HttpPost("Restore")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult Restore()
    {
        var error = _runner.RestoreHere();
        return error is null ? Accepted() : BadRequest(error);
    }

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
}
