using System.Net.Http;

namespace Bosun.Rclone;

/// <summary>
/// Builds the <see cref="HttpClient"/> every <see cref="RcloneClient"/> call goes through (bs-yr3c).
/// </summary>
/// <remarks>
/// <b>The rc API is on loopback and must never go through a proxy.</b> A plain <see cref="HttpClient"/>
/// takes the system proxy settings, and with <c>HTTP_PROXY</c> set and no matching <c>NO_PROXY</c> .NET does
/// not bypass the proxy for 127.0.0.1 (reported on .NET 10.0.12). Every rc call would then go to the proxy:
/// the health check would fail, nothing would mount, and the rc Basic credential (a bearer secret for
/// <c>mount/mount</c> and <c>mount/unmount</c>) would be sent to the proxy in clear text. The handler is
/// therefore built with <see cref="SocketsHttpHandler.UseProxy"/> off, whatever the environment says.
/// </remarks>
public static class RcloneHttpClientFactory
{
    /// <summary>The client for the rc API on <c>127.0.0.1:<paramref name="port"/></c>.</summary>
    /// <remarks>
    /// <see cref="HttpClient.Timeout"/> is infinite on purpose (bs-x57): <see cref="RcloneClient"/> enforces its
    /// own explicit timeout on every call and reports it as <see cref="RcloneRcTimeoutException"/>. The default
    /// blanket 100 s timeout would be a second, unrelated clock that surfaces as a bare
    /// <see cref="TaskCanceledException"/> -- the exception that silently killed the supervisor loop.
    /// Creating the client does no I/O: no socket is touched until a request is sent.
    /// </remarks>
    public static HttpClient Create(int port) =>
        new(CreateHandler(), disposeHandler: true)
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = Timeout.InfiniteTimeSpan,
        };

    internal static SocketsHttpHandler CreateHandler() => new() { UseProxy = false };
}
