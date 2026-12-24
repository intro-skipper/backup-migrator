using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.BackupMigrator.Api;
using Jellyfin.Plugin.BackupMigrator.Configuration;
using Jellyfin.Plugin.BackupMigrator.Mcp;
using Jellyfin.Plugin.BackupMigrator.Services;
using Jellyfin.Server.Implementations.SystemBackupService;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.SystemBackupService;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.BackupMigrator.Tests;

public class McpTests
{
    private const string Start = """{"mappings":[{"from":"/a","to":"/b"}],"targetPathSeparator":"/"}""";

    private readonly PluginConfiguration _config = new();
    private readonly Clock _clock = new();
    private readonly McpAccess _access;
    private readonly MigrationRunner _runner;
    private readonly McpServer _server;
    private Action _save = () => { };
    private bool _scanRunning;

    public McpTests()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        _access = new McpAccess(() => _config, () => _save(), _clock);
        _runner = new MigrationRunner(
            MigrationRunnerTests.Fake<IBackupService>(("CreateBackupAsync", () => Task.FromException<BackupManifestDto>(new IOException("no backup")))),
            MigrationRunnerTests.Fake<ILibraryManager>(("get_IsScanRunning", () => _scanRunning)),
            MigrationRunnerTests.Fake<IHostApplicationLifetime>(("get_ApplicationStopping", () => CancellationToken.None)),
            MigrationRunnerTests.Fake<IApplicationPaths>(("get_DataPath", () => dir)),
            NullLogger<MigrationRunner>.Instance);
        _server = new McpServer(new McpTools(_runner, null!, _access, NullLogger<McpTools>.Instance));
    }

    [Fact]
    public void KeysExpireAndCanBeReplacedAndRevoked()
    {
        Assert.Null(_access.Authenticate("Bearer "));
        Assert.Null(_access.GetInfo().Expires);

        var first = _access.Create(allowStart: true);
        Assert.True(_access.Authenticate("Bearer " + first.Key)!.AllowStart);
        Assert.DoesNotContain(first.Key, _config.McpKeyHash, StringComparison.OrdinalIgnoreCase);
        Assert.Null(_access.Authenticate(first.Key));
        Assert.Null(_access.Authenticate("Bearer " + first.Key + "x"));
        Assert.Null(_access.Authenticate("Bearer " + _config.McpKeyHash));
        Assert.Null(_access.Authenticate(null));

        var second = _access.Create(allowStart: false);
        Assert.Null(_access.Authenticate("Bearer " + first.Key));
        Assert.False(_access.Authenticate("Bearer " + second.Key)!.AllowStart);

        _clock.Now += McpAccess.Lifetime;
        Assert.Null(_access.Authenticate("Bearer " + second.Key));
        Assert.Null(_access.GetInfo().Expires);

        var third = _access.Create(allowStart: true);
        _access.Revoke();
        Assert.Null(_access.Authenticate("Bearer " + third.Key));
    }

    [Fact]
    public void ADeletionThatCannotBeSavedIsReported()
    {
        var key = _access.Create(allowStart: false).Key;
        _save = () => throw new IOException("read-only");
        Assert.Throws<IOException>(_access.Revoke);
        Assert.Null(_access.Authenticate("Bearer " + key));
        Assert.True(_access.GetInfo().DeletionNotSaved);

        _save = () => { };
        _access.Revoke();
        Assert.False(_access.GetInfo().DeletionNotSaved);
    }

    [Fact]
    public void AKeyThatCannotBeSavedKeepsTheOldOne()
    {
        var key = _access.Create(allowStart: false).Key;
        _save = () => throw new IOException("read-only");
        Assert.Throws<IOException>(() => _access.Create(allowStart: true));
        Assert.False(_access.Authenticate("Bearer " + key)!.AllowStart);
    }

    [Theory]
    [InlineData("")]
    [InlineData("zz")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    public void ADamagedHashMatchesNothing(string hash)
    {
        var key = _access.Create(false).Key;
        _config.McpKeyHash = hash;
        Assert.Null(_access.Authenticate("Bearer " + key));
    }

    [Theory]
    [InlineData("ok", 200)]
    [InlineData("no key", 401)]
    [InlineData("wrong key", 401)]
    [InlineData("origin", 403)]
    [InlineData("remote", 403)]
    [InlineData("proxy", 403)]
    [InlineData("forwarded", 403)]
    [InlineData("text", 415)]
    [InlineData("not json", 400)]
    [InlineData("duplicate", 400)]
    [InlineData("notification", 202)]
    public async Task GuardsTheEndpoint(string request, int status)
    {
        var key = _access.Create(false).Key;
        var context = Context(key, request switch
        {
            "not json" => "{",
            "duplicate" => """{"jsonrpc":"2.0","id":1,"method":"ping","method":"tools/list"}""",
            "notification" => """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            _ => """{"jsonrpc":"2.0","id":1,"method":"ping"}""",
        });
        switch (request)
        {
            case "no key": context.Request.Headers.Remove("Authorization"); break;
            case "wrong key": context.Request.Headers.Authorization = "Bearer bmcp_x"; break;
            case "origin": context.Request.Headers.Origin = "http://localhost:8096"; break;
            case "proxy": context.Request.Headers["X-Forwarded-For"] = "192.168.1.2"; break;
            case "forwarded": context.Request.Headers["Forwarded"] = "for=192.168.1.2"; break;
            case "text": context.Request.ContentType = "text/plain"; break;
        }

        var (actual, body) = await Post(context, isLocal: request != "remote");
        Assert.Equal(status, actual);
        if (request == "ok")
        {
            Assert.Equal("""{"jsonrpc":"2.0","id":1,"result":{}}""", body);
        }

        // The client shows the body, so the user learns what to change.
        var reason = request switch
        {
            "origin" => "browsers",
            "proxy" => "restart Jellyfin",
            "forwarded" => "X-Forwarded-For instead",
            "remote" => "replace the default",
            _ => null,
        };
        if (reason is not null)
        {
            Assert.DoesNotContain("\\u", body, StringComparison.Ordinal);
            Assert.Contains(reason, (string)JsonNode.Parse(body!)!["error"]!["message"]!, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task LimitsTheNumberOfRequests()
    {
        var key = _access.Create(false).Key;
        for (var i = 0; i < McpAccess.RequestsPerMinute; i++)
        {
            Assert.Equal(200, (await Post(Context(key, """{"jsonrpc":"2.0","id":1,"method":"ping"}"""))).Status);
        }

        Assert.Equal(429, (await Post(Context(key, "{}"))).Status);
        _clock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(400, (await Post(Context(key, "{}"))).Status);
    }

    [Theory]
    [InlineData("2025-06-18", "2025-06-18")]
    [InlineData("2024-11-05", "2025-11-25")]
    [InlineData("2025-03-26", "2025-11-25")]
    [InlineData("2026-07-28", "2025-11-25")]
    public void OlderClientsInitialize(string requested, string answered)
    {
        var response = Send("initialize", $$"""{"protocolVersion":"{{requested}}","capabilities":{} }""");
        Assert.Equal(answered, (string?)response.Body!["result"]!["protocolVersion"]);
        Assert.Equal(-32601, ErrorCode(Send("nonsense", "{}")));
    }

    [Fact]
    public void ModernRequestsNeedMatchingHeaders()
    {
        var ok = SendModern("server/discover");
        Assert.Equal(200, ok.StatusCode);
        Assert.Equal("complete", (string?)ok.Body!["result"]!["resultType"]);
        Assert.Contains(McpServer.Modern, ok.Body.ToJsonString(), StringComparison.Ordinal);

        Assert.Equal((404, -32601), StatusAndCode(SendModern("initialize")));
        Assert.Equal((400, -32020), StatusAndCode(SendModern("tools/list", h => h["Mcp-Method"] = "tools/call")));
        Assert.Equal((400, -32020), StatusAndCode(SendModern("tools/list", h => h["MCP-Protocol-Version"] = "2025-11-25")));
        Assert.Equal((400, -32020), StatusAndCode(SendModern("tools/list", h => h.Remove("MCP-Protocol-Version"))));
        Assert.Equal((400, -32022), StatusAndCode(SendModern("tools/list", version: "1900-01-01")));
        Assert.Equal((400, -32602), StatusAndCode(Send("tools/list", "{}", new HeaderDictionary { ["MCP-Protocol-Version"] = McpServer.Modern })));

        Assert.Equal((400, -32020), StatusAndCode(SendModern("tools/call", tool: "get_status")));
        Assert.Equal((400, -32020), StatusAndCode(SendModern("tools/call", h => h["Mcp-Name"] = "=?base64?!?=", tool: "get_status")));
        Assert.Equal(200, SendModern("tools/call", h => h["Mcp-Name"] = "get_status", tool: "get_status").StatusCode);
        var encoded = "=?base64?" + Convert.ToBase64String("get_status"u8) + "?=";
        Assert.Equal(200, SendModern("tools/call", h => h["Mcp-Name"] = encoded, tool: "get_status").StatusCode);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"jsonrpc":"2.0","id":null,"method":"ping"}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1.5,"method":"ping"}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"ping","params":[]}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"result":{}}""")]
    [InlineData("""{"id":1,"method":"ping"}""")]
    public void RefusesMalformedMessages(string message)
        => Assert.Equal(400, _server.Handle(JsonElement.Parse(message), new HeaderDictionary(), true).StatusCode);

    [Fact]
    public void ReadOnlyKeysCannotStart()
    {
        string[] Names(bool allowStart) => Send("tools/list", "{}", allowStart: allowStart).Body!["result"]!["tools"]!.AsArray()
            .Select(t => (string)t!["name"]!).ToArray();
        Assert.Equal(["read_guide", "get_server_folders", "get_status", "check_restore"], Names(false));
        Assert.Equal(["read_guide", "get_server_folders", "get_status", "check_restore", "start_migration", "cancel_migration"], Names(true));

        Assert.True(Call("start_migration", Start, allowStart: false).IsError);
        Assert.True(Call("cancel_migration", "{}", allowStart: false).IsError);
        Assert.Equal("Idle", _runner.GetStatus(0).State);
        Assert.Equal(-32602, ErrorCode(Send("tools/call", """{"name":"restore"}""")));
    }

    [Theory]
    [InlineData("""{"targetPathSeparator":"/"}""", "required")]
    [InlineData("""{"mappings":[{"from":"/a","to":"/b"}]}""", "required")]
    [InlineData("""{"mappings":[{"from":"/a","to":"/b"}],"targetPathSeparator":"/","includeMetdata":false}""", "schema")]
    [InlineData("""{"mappings":"x","targetPathSeparator":"/"}""", "schema")]
    [InlineData("""{"mappings":null,"targetPathSeparator":"/"}""", "source and a target")]
    [InlineData("""{"mappings":[null],"targetPathSeparator":"/"}""", "source and a target")]
    [InlineData("""{"mappings":[{"from":"a","to":"/b"}],"targetPathSeparator":"/"}""", "absolute")]
    [InlineData("""{"mappings":[{"from":"/a\nx","to":"/b"}],"targetPathSeparator":"/"}""", "control")]
    [InlineData("""{"mappings":[{"from":"/a","to":" \\\\host\\share"}],"targetPathSeparator":"\\"}""", "network share")]
    [InlineData("""{"mappings":[{"from":"/a","to":"//host/share"}],"targetPathSeparator":"/"}""", "network share")]
    [InlineData("""{"mappings":[{"from":"/a","to":"\\/host/share"}],"targetPathSeparator":"\\"}""", "network share")]
    public void RefusesBadStarts(string arguments, string reason)
    {
        var (isError, text) = Call("start_migration", arguments);
        Assert.True(isError);
        Assert.Contains(reason, text, StringComparison.Ordinal);
        Assert.Equal("Idle", _runner.GetStatus(0).State);
    }

    [Fact]
    public async Task LimitsStartsButNotRefusedOnes()
    {
        _scanRunning = true;
        for (var i = 0; i < 5; i++)
        {
            Assert.Contains("scan", Call("start_migration", Start).Text, StringComparison.Ordinal);
        }

        _scanRunning = false;
        for (var i = 0; i < McpAccess.StartsPerHour; i++)
        {
            Assert.False(Call("start_migration", Start).IsError);
            for (var j = 0; j < 500 && _runner.GetStatus(0).State == "Running"; j++)
            {
                await Task.Delay(10);
            }
        }

        Assert.Contains("per hour", Call("start_migration", Start).Text, StringComparison.Ordinal);
        _clock.Now += TimeSpan.FromHours(1);

        // The total for one key also holds after a restart, so it is in the configuration.
        Assert.Equal(McpAccess.StartsPerHour, _config.McpStarts);
        _config.McpStarts = McpAccess.StartsPerKey;
        Assert.Contains("one key", Call("start_migration", Start).Text, StringComparison.Ordinal);
        _access.Create(allowStart: true);
        Assert.False(Call("start_migration", Start).IsError);
    }

    [Fact]
    public void ToolsAnswer()
    {
        Assert.Contains("# Guide for AI assistants", Call("read_guide", "{}").Text, StringComparison.Ordinal);
        Assert.Contains("\"state\":\"Idle\"", Call("get_status", """{"since":0}""").Text, StringComparison.Ordinal);
        Assert.Contains("no migrated backup", Call("check_restore", null).Text, StringComparison.Ordinal);
        Assert.True(Call("check_restore", """{"x":1}""").IsError);

        // Some clients send null instead of leaving the arguments out.
        Assert.False(Call("check_restore", "null").IsError);
        Assert.False(Call("get_status", "null").IsError);
        Assert.True(Call("start_migration", "null").IsError);

        // The provider is null here, so this fails; the assistant must not see how.
        var (isError, text) = Call("get_server_folders", null);
        Assert.True(isError);
        Assert.DoesNotContain("reference", text, StringComparison.OrdinalIgnoreCase);
    }

    private static int? ErrorCode(McpResponse response) => (int?)response.Body!["error"]?["code"];

    private static (int Status, int? Code) StatusAndCode(McpResponse response) => (response.StatusCode, ErrorCode(response));

    private static DefaultHttpContext Context(string key, string body)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.2");
        context.Request.Headers.Authorization = "Bearer " + key;
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        return context;
    }

    private async Task<(int Status, string? Body)> Post(HttpContext context, bool isLocal = true)
    {
        var controller = new McpController(
            _server,
            _access,
            MigrationRunnerTests.Fake<INetworkManager>(("IsInLocalNetwork", () => isLocal)),
            NullLogger<McpController>.Instance)
        {
            ControllerContext = new() { HttpContext = context },
        };
        return await controller.Post() switch
        {
            ContentResult c => (c.StatusCode!.Value, c.Content),
            StatusCodeResult s => (s.StatusCode, null),
            var other => throw new InvalidOperationException(other.ToString()),
        };
    }

    private McpResponse Send(string method, string parameters, IHeaderDictionary? headers = null, bool allowStart = true)
        => _server.Handle(
            JsonElement.Parse($$"""{"jsonrpc":"2.0","id":"x","method":"{{method}}","params":{{parameters}} }"""),
            headers ?? new HeaderDictionary(),
            allowStart);

    private McpResponse SendModern(string method, Action<IHeaderDictionary>? change = null, string? tool = null, string version = McpServer.Modern)
    {
        var headers = new HeaderDictionary { ["MCP-Protocol-Version"] = version, ["Mcp-Method"] = method };
        change?.Invoke(headers);
        var parameters = new JsonObject
        {
            ["_meta"] = new JsonObject
            {
                ["io.modelcontextprotocol/protocolVersion"] = version,
                ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject(),
            },
        };
        if (tool is not null)
        {
            parameters["name"] = tool;
        }

        return Send(method, parameters.ToJsonString(), headers);
    }

    private (bool IsError, string Text) Call(string tool, string? arguments, bool allowStart = true)
    {
        var parameters = arguments is null ? $$"""{"name":"{{tool}}"}""" : $$"""{"name":"{{tool}}","arguments":{{arguments}} }""";
        var result = Send("tools/call", parameters, allowStart: allowStart).Body!["result"]!;
        return ((bool)result["isError"]!, (string)result["content"]![0]!["text"]!);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
