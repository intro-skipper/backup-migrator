using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.BackupMigrator.Services;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.BackupMigrator.Mcp;

/// <summary>What a tool returns to the assistant.</summary>
/// <param name="Text">The result or the reason it failed.</param>
/// <param name="IsError">Whether the tool failed.</param>
public sealed record McpToolResult(string Text, bool IsError = false);

/// <summary>
/// The tools of the MCP endpoint. Restoring and downloading a backup are left out on
/// purpose: a restore replaces this server's database, and a backup contains password
/// hashes and access tokens. Only the user does these, on the plugin's page.
/// </summary>
public sealed class McpTools
{
    private const string NoArguments = """{ "type": "object", "additionalProperties": false }""";

    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,

        // A misspelled option must not silently become its default.
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,

        // The text is not put into HTML; escaped paths are hard to read.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Tool[] _all =
    [
        new(
            "read_guide",
            "Returns the guide for assistants: what to ask the user, how to choose the paths, and how to restore and check. Read it before anything else.",
            NoArguments,
            ReadOnly: true,
            (t, _) => new(t._guide.Value)),
        new(
            "get_server_folders",
            "Returns this server's directories, guessed install type, library folders and other folders, the default directories of known install types, and the paths of the last migration.",
            NoArguments,
            ReadOnly: true,
            (t, _) => Json(t._suggestions.Get())),
        new(
            "get_status",
            "Returns the state (Idle, Running, Succeeded, Failed or Cancelled) and the log of the current or last migration. For only the new log lines, pass the last nextIndex and runId.",
            """
            {
              "type": "object",
              "properties": {
                "since": { "type": "integer", "minimum": 0, "description": "The last nextIndex." },
                "runId": { "type": "string", "description": "The runId that came with it." }
              },
              "additionalProperties": false
            }
            """,
            ReadOnly: true,
            (t, arguments) =>
            {
                var a = Read<StatusArguments>(arguments);
                return Json(t._runner.GetStatus(a.Since, a.RunId));
            }),
        new(
            "check_restore",
            "Returns why the migrated backup cannot be restored into this server, if so. It restores nothing. This can take many seconds.",
            NoArguments,
            ReadOnly: true,
            (t, _) =>
            {
                // A folder on a share that does not answer can take very long, so calls must not pile up.
                var check = t._runner.CheckRestoreAsync(out var joined);
                return joined && !check.IsCompleted
                    ? new("A check is still running. Wait a while, then call this again.", true)
                    : Json(new Api.RestoreCheckDto(check.GetAwaiter().GetResult()));
            }),
        new(
            "start_migration",
            "Creates a full backup of this server and a migrated copy of it, in the background. It does not change the running server and does not move media files. Only call this after the user has confirmed every path. Then follow get_status.",
            """
            {
              "type": "object",
              "properties": {
                "mappings": {
                  "type": "array",
                  "description": "Every folder that moves. A folder inside a listed one moves with it unless it is listed too: compare the list with every folder from get_server_folders, and list a nested folder that stays with the same from and to. All other folders that are not listed keep their path.",
                  "items": {
                    "type": "object",
                    "properties": {
                      "from": { "type": "string", "description": "The current path, as get_server_folders returns it." },
                      "to": { "type": "string", "description": "The new path, as the new server sees it." }
                    },
                    "required": ["from", "to"],
                    "additionalProperties": false
                  }
                },
                "targetPathSeparator": { "type": "string", "enum": ["/", "\\"], "description": "The path style of the new server: / for Linux, Docker and macOS, \\ for Windows." },
                "resetEncodingSettings": { "type": "boolean", "default": true, "description": "Reset the transcoding settings. Turn it off if only folders on the same server change." },
                "resetNetworkSettings": { "type": "boolean", "default": false, "description": "Reset port, addresses, HTTPS certificate and known proxies." },
                "includeMetadata": { "type": "boolean", "default": true },
                "includeSubtitles": { "type": "boolean", "default": true },
                "includeTrickplay": { "type": "boolean", "default": true },
                "includeIntroSkipper": { "type": "boolean", "default": true }
              },
              "required": ["mappings", "targetPathSeparator"],
              "additionalProperties": false
            }
            """,
            ReadOnly: false,
            (t, arguments) => t.Start(arguments)),
        new(
            "cancel_migration",
            "Asks the running migration to stop. A backup that Jellyfin is creating finishes first.",
            NoArguments,
            ReadOnly: false,
            (t, _) => t._runner.Cancel() is { } error ? new(error.Message, true) : new("The migration was asked to stop. Follow get_status.")),
    ];

    private readonly MigrationRunner _runner;
    private readonly SuggestionProvider _suggestions;
    private readonly McpAccess _access;
    private readonly ILogger<McpTools> _logger;
    private readonly Lazy<string> _guide = new(ReadGuide);

    public McpTools(MigrationRunner runner, SuggestionProvider suggestions, McpAccess access, ILogger<McpTools> logger)
    {
        _runner = runner;
        _suggestions = suggestions;
        _access = access;
        _logger = logger;
    }

    /// <summary>Reports whether there is a tool with this name.</summary>
    public static bool Exists(string name) => _all.Any(t => t.Name == name);

    /// <summary>Returns the definitions of the tools that the caller may use.</summary>
    public static JsonArray List(bool allowStart)
        => new(_all
            .Where(t => t.ReadOnly || allowStart)
            .Select(t => (JsonNode)new JsonObject
            {
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["inputSchema"] = JsonNode.Parse(t.InputSchema),
                ["annotations"] = new JsonObject { ["readOnlyHint"] = t.ReadOnly, ["openWorldHint"] = false },
            })
            .ToArray());

    /// <summary>Runs a tool.</summary>
    public McpToolResult Call(string name, JsonElement? arguments, bool allowStart)
    {
        var tool = _all.First(t => t.Name == name);
        if (!tool.ReadOnly && !allowStart)
        {
            _logger.LogWarning("MCP: refused {Tool}, because the key may only read", tool.Name);
            return new("This key may only read. The user can create a key that may start migrations on the plugin's page, or start it there.", true);
        }

        _logger.LogInformation("MCP: {Tool}", tool.Name);
        try
        {
            if (tool.InputSchema == NoArguments)
            {
                Read<EmptyArguments>(arguments);
            }

            return tool.Run(this, arguments);
        }
        catch (JsonException e)
        {
            return new($"The arguments do not match the input schema (at {e.Path ?? "$"}).", true);
        }
        catch (Exception e)
        {
            // The message could hold anything, so it stays in the server's log.
            _logger.LogError(e, "MCP tool {Tool} failed", tool.Name);
            return new("The tool failed. The reason is in Jellyfin's log.", true);
        }
    }

    private McpToolResult Start(JsonElement? arguments)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } a
            || !a.TryGetProperty("mappings", out _)
            || !a.TryGetProperty("targetPathSeparator", out _))
        {
            return new("mappings and targetPathSeparator are required.", true);
        }

        var request = Read<MigrationRequest>(arguments);
        foreach (var path in (request.Mappings ?? []).SelectMany(m => new[] { m?.From, m?.To }))
        {
            // Such a path would add lines of its own to Jellyfin's log.
            if (path is not null && path.Any(char.IsControl))
            {
                return new("A path contains a control character.", true);
            }
        }

        // The restore check looks for the new folders. On Windows, looking for a share logs
        // in to its host, so an assistant must not choose that host.
        if ((request.Mappings ?? []).Any(m => m?.To is { } to && IsNetworkPath(to)))
        {
            return new("A new path is a network share. For security, the user must start this migration on the plugin's page.", true);
        }

        if (_access.FindStartProblem() is { } problem)
        {
            return new(problem, true);
        }

        if (_runner.Start(request) is { } error)
        {
            return new(error.Message, true);
        }

        _access.CountStart();
        return new("The migration has started. Follow get_status.");
    }

    private static bool IsNetworkPath(string path)
    {
        var p = path.Trim();
        return p.Length > 1 && (p[0] is '/' or '\\') && (p[1] is '/' or '\\');
    }

    private static T Read<T>(JsonElement? arguments)
        where T : new()
        => arguments is { ValueKind: not JsonValueKind.Null } a ? a.Deserialize<T>(_json) ?? throw new JsonException() : new T();

    private static McpToolResult Json<T>(T value) => new(JsonSerializer.Serialize(value, _json));

    private static string ReadGuide()
    {
        using var reader = new StreamReader(typeof(McpTools).Assembly.GetManifestResourceStream("AI-GUIDE.md")!);
        return reader.ReadToEnd();
    }

    private sealed record Tool(
        string Name,
        string Description,
        string InputSchema,
        bool ReadOnly,
        Func<McpTools, JsonElement?, McpToolResult> Run);

    private sealed class EmptyArguments
    {
    }

    private sealed class StatusArguments
    {
        public int Since { get; set; }

        public string? RunId { get; set; }
    }
}
