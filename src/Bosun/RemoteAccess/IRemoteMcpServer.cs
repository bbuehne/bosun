using Bosun.Remote.Mcp;
using Bosun.Remote.Tools;

namespace Bosun.RemoteAccess;

/// <summary>
/// The one running remote MCP listener, as <see cref="RemoteMcpListener"/> sees it (ADR-024,
/// bs-4xw.21). A seam so tests never open a socket: the default suite supplies a fake factory, and only
/// <see cref="RemoteMcpServerFactory"/> builds the real server.
/// </summary>
public interface IRemoteMcpServer : IAsyncDisposable
{
    /// <summary>Binds and starts listening. Throws when it cannot (port in use, invalid options).</summary>
    Task StartAsync(CancellationToken cancellationToken);

    /// <summary>Stops listening. A no-op when not started.</summary>
    Task StopAsync(CancellationToken cancellationToken);
}

/// <summary>Builds an <see cref="IRemoteMcpServer"/> for validated options and a tool registry.</summary>
public interface IRemoteMcpServerFactory
{
    /// <summary>Creates a server that is not yet started. May throw for options it will not accept.</summary>
    IRemoteMcpServer Create(RemoteMcpServerOptions options, ToolRegistry registry);
}
