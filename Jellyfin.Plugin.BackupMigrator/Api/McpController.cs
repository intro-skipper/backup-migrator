using System.Net.Mime;
using System.Text.Json;
using Jellyfin.Plugin.BackupMigrator.Mcp;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Common.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.BackupMigrator.Api;

/// <summary>
/// The MCP endpoint for AI assistants. Jellyfin's own authorization is off here,
/// because the endpoint checks its own key, which is good for nothing else.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("BackupMigrator/Mcp")]
[ApiExplorerSettings(IgnoreApi = true)]
public class McpController : ControllerBase
{
    private const int MaxBodySize = 64 * 1024;

    private static readonly JsonDocumentOptions _strict = new() { AllowDuplicateProperties = false };

    private readonly McpServer _server;
    private readonly McpAccess _access;
    private readonly INetworkManager _network;
    private readonly ILogger<McpController> _logger;

    public McpController(McpServer server, McpAccess access, INetworkManager network, ILogger<McpController> logger)
    {
        _server = server;
        _access = access;
        _network = network;
        _logger = logger;
    }

    /// <summary>Answers one JSON-RPC message.</summary>
    [HttpPost]
    [RequestSizeLimit(MaxBodySize)]
    public async Task<ActionResult> Post()
    {
        Response.Headers.CacheControl = "no-store";

        // Browsers send an Origin, MCP clients do not. Refusing all of them also stops
        // DNS rebinding, where the origin looks like this server.
        if (Request.Headers.ContainsKey("Origin"))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        // Jellyfin removes these headers when they come from a known proxy. If one is
        // left, the address is the proxy's, and the client can be anywhere.
        var address = HttpContext.GetNormalizedRemoteIP();
        if (Request.Headers.ContainsKey("X-Forwarded-For")
            || Request.Headers.ContainsKey("Forwarded")
            || !_network.IsInLocalNetwork(address))
        {
            _logger.LogWarning("MCP: refused a request from outside the local network or through an unknown proxy ({Address})", address);
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (_access.Authenticate(Request.Headers.Authorization) is not { } key)
        {
            _logger.LogWarning("MCP: refused a request without a valid key from {Address}", address);
            Response.Headers.WWWAuthenticate = "Bearer";
            return StatusCode(StatusCodes.Status401Unauthorized);
        }

        if (!_access.TryRequest())
        {
            Response.Headers.RetryAfter = "60";
            return StatusCode(StatusCodes.Status429TooManyRequests);
        }

        if (!Request.HasJsonContentType())
        {
            return StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }

        McpResponse response;
        try
        {
            using var message = await JsonDocument.ParseAsync(Request.Body, _strict, HttpContext.RequestAborted).ConfigureAwait(false);
            response = _server.Handle(message.RootElement, Request.Headers, key.AllowStart);
        }
        catch (JsonException)
        {
            response = McpServer.NotJson();
        }
        catch (BadHttpRequestException e)
        {
            return StatusCode(e.StatusCode);
        }

        return response.Body is null
            ? StatusCode(response.StatusCode)
            : new ContentResult
            {
                StatusCode = response.StatusCode,
                ContentType = MediaTypeNames.Application.Json,
                Content = response.Body.ToJsonString(),
            };
    }
}
