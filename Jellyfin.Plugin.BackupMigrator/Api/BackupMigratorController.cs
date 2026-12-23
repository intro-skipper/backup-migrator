using System.Net.Mime;
using Jellyfin.Plugin.BackupMigrator.Mcp;
using Jellyfin.Plugin.BackupMigrator.Services;
using MediaBrowser.Common.Api;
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

/// <summary>A request for a new MCP key.</summary>
/// <param name="AllowStart">Whether the key may start and cancel migrations.</param>
public sealed record McpKeyRequest(bool AllowStart);

/// <summary>API for the plugin page. Administrators only.</summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("BackupMigrator")]
[Produces(MediaTypeNames.Application.Json)]
public class BackupMigratorController : ControllerBase
{
    private readonly MigrationRunner _runner;
    private readonly SuggestionProvider _suggestions;
    private readonly McpAccess _mcpAccess;

    public BackupMigratorController(MigrationRunner runner, SuggestionProvider suggestions, McpAccess mcpAccess)
    {
        _runner = runner;
        _suggestions = suggestions;
        _mcpAccess = mcpAccess;
    }

    /// <summary>Returns the paths to offer as mapping sources.</summary>
    [HttpGet("Suggestions")]
    public ActionResult<SuggestionsDto> GetSuggestions() => _suggestions.Get();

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
    public async Task<ActionResult<RestoreCheckDto>> CheckRestore()
        => new RestoreCheckDto(await _runner.CheckRestoreAsync(out _).ConfigureAwait(false));

    /// <summary>Restores the migrated backup into this server and restarts it.</summary>
    /// <param name="id">The OutputId from the status; refused when there is another backup by now.</param>
    [HttpPost("Restore")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Restore([FromQuery] string? id = null)
        => ToResult(await _runner.RestoreHereAsync(id).ConfigureAwait(false));

    /// <summary>Downloads the migrated backup.</summary>
    /// <param name="id">The OutputId from the status; not found when there is another backup by now.</param>
    [HttpGet("Download")]
    [Produces("application/zip")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult Download([FromQuery] string? id = null)
    {
        var output = _runner.GetOutputPath(id);
        if (output is null)
        {
            return NotFound();
        }

        return PhysicalFile(output, "application/zip", Path.GetFileName(output), enableRangeProcessing: true);
    }

    /// <summary>Returns whether there is a key for the MCP endpoint, but not the key.</summary>
    [HttpGet("McpKey")]
    public ActionResult<McpKeyInfo> GetMcpKey() => _mcpAccess.GetInfo();

    /// <summary>Creates a key for the MCP endpoint, which replaces the one from before.</summary>
    [HttpPost("McpKey")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public ActionResult<NewMcpKey> CreateMcpKey([FromBody] McpKeyRequest request) => _mcpAccess.Create(request.AllowStart);

    /// <summary>Removes the key, which turns the MCP endpoint off.</summary>
    [HttpDelete("McpKey")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult DeleteMcpKey()
    {
        _mcpAccess.Revoke();
        return NoContent();
    }

    private ActionResult ToResult(RunnerError? error)
        => error is null ? Accepted() : error.IsConflict ? Conflict(error.Message) : BadRequest(error.Message);
}
