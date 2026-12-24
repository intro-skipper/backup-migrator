using System.Net.Mime;
using System.Text.Encodings.Web;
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

    // Some clients show the response as it is, so characters such as > and ' stay readable.
    // The response is never put into HTML.
    private static readonly JsonSerializerOptions _readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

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
            return ToResult(McpServer.Forbidden("Requests from browsers are not allowed."));
        }

        // Jellyfin never reads this header, not even from a known proxy, so the client
        // can be anywhere.
        var address = HttpContext.GetNormalizedRemoteIP();
        if (Request.Headers.ContainsKey("Forwarded"))
        {
            _logger.LogWarning("MCP: refused a request with a Forwarded header ({Address})", address);
            return ToResult(McpServer.Forbidden(
                "The request came through a reverse proxy that sends the Forwarded header, which Jellyfin does not support. Make the proxy send X-Forwarded-For instead, or connect to Jellyfin directly."));
        }

        // Jellyfin removes this header when it comes from a known proxy. If it is left,
        // the address is the proxy's, and the client can be anywhere.
        if (Request.Headers.ContainsKey("X-Forwarded-For"))
        {
            _logger.LogWarning("MCP: refused a request through an unknown proxy ({Address})", address);
            return ToResult(McpServer.Forbidden(
                "The request came through a reverse proxy that Jellyfin does not know. Add the proxy under Dashboard > Networking > Known proxies and restart Jellyfin, or connect to Jellyfin directly. Jellyfin's log has the address."));
        }

        // The address stays in the log: behind a proxy it could be an internal one.
        if (!_network.IsInLocalNetwork(address))
        {
            _logger.LogWarning("MCP: refused a request from outside the local network ({Address})", address);
            return ToResult(McpServer.Forbidden(
                "Jellyfin does not count this client's address as local. VPN addresses, such as Tailscale's, must be added under Dashboard > Networking > LAN networks. If that field is empty, also add your home network, because entries there replace the default private networks. Jellyfin's log has the address."));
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

        return ToResult(response);
    }

    private ActionResult ToResult(McpResponse response)
        => response.Body is null
            ? StatusCode(response.StatusCode)
            : new ContentResult
            {
                StatusCode = response.StatusCode,
                ContentType = MediaTypeNames.Application.Json,
                Content = response.Body.ToJsonString(_readable),
            };
}
