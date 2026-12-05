using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Bosun.Remote.Mcp;

/// <summary>
/// The checks every request passes before the MCP endpoint sees it (ADR-024, bs-4xw.10). Runs first,
/// on every path and every method, in this order:
/// <list type="number">
/// <item><b>Origin.</b> Any request with an <c>Origin</c> header is refused. The caller is
/// claude.ai's server side, not a browser page; a browser always sends Origin on a cross-site request,
/// so this shuts out a web page the maintainer happens to have open.</item>
/// <item><b>Host.</b> The <c>Host</c> header must equal the tunnel hostname, ignoring case, and
/// nothing else: a port suffix is NOT accepted. cloudflared forwards the public hostname as the
/// client sent it, and an HTTPS client omits the default port, so a legitimate request has none. A
/// DNS-rebinding page arrives with its own hostname, or with <c>127.0.0.1:port</c>, and is refused.</item>
/// <item><b>Token.</b> Exactly one <c>Cf-Access-Jwt-Assertion</c> header that
/// <see cref="IAccessTokenVerifier"/> accepts.</item>
/// </list>
/// There is no bypass: no path, method, address or header skips a check. Every refusal is the same
/// bare 403 with a fixed short body, so a caller learns nothing about which check failed (a 401 would
/// invite an MCP client to start an OAuth flow that this server does not offer). The reason is logged
/// at Warning by name; the token and the header values are never logged.
/// </summary>
public sealed class RequestGate
{
    public const string TokenHeader = "Cf-Access-Jwt-Assertion";

    private readonly RequestDelegate _next;
    private readonly RemoteMcpServerOptions _options;
    private readonly IAccessTokenVerifier _verifier;
    private readonly ILogger _logger;

    public RequestGate(RequestDelegate next, RemoteMcpServerOptions options, IAccessTokenVerifier verifier, ILogger logger)
    {
        _next = next;
        _options = options;
        _verifier = verifier;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;

        if (request.Headers.ContainsKey("Origin"))
        {
            await RejectAsync(context, "an Origin header was present").ConfigureAwait(false);
            return;
        }

        var host = request.Headers.Host;
        if (host.Count != 1 || !string.Equals(host[0], _options.TunnelHostname, StringComparison.OrdinalIgnoreCase))
        {
            await RejectAsync(context, "the Host header is not the tunnel hostname").ConfigureAwait(false);
            return;
        }

        var tokens = request.Headers[TokenHeader];
        if (tokens.Count != 1 || string.IsNullOrWhiteSpace(tokens[0]))
        {
            await RejectAsync(context, tokens.Count == 0 ? "no Access token" : "an unusable Access token header").ConfigureAwait(false);
            return;
        }

        var result = await _verifier.VerifyAsync(tokens[0]!, context.RequestAborted).ConfigureAwait(false);
        if (!result.IsValid)
        {
            await RejectAsync(context, "the Access token was refused (" + result.Rejection + ")").ConfigureAwait(false);
            return;
        }

        await _next(context).ConfigureAwait(false);
    }

    private Task RejectAsync(HttpContext context, string reason)
    {
        _logger.LogWarning("Refused a remote request: {Reason}.", reason);
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.ContentType = "text/plain";
        return context.Response.WriteAsync("Forbidden");
    }
}
