using Bosun.Remote.Mcp;
using Bosun.Remote.Tools;
using Microsoft.Extensions.Logging;

namespace Bosun.RemoteAccess;

/// <summary>
/// The production <see cref="IRemoteMcpServerFactory"/>: wraps <see cref="RemoteMcpServer"/> with Bosun's
/// logger factory and clock. Constructing the factory does nothing; <see cref="Create"/> builds the
/// server object (no socket), and only <see cref="IRemoteMcpServer.StartAsync"/> binds 127.0.0.1.
/// </summary>
public sealed class RemoteMcpServerFactory(ILoggerFactory loggerFactory, TimeProvider time) : IRemoteMcpServerFactory
{
    public IRemoteMcpServer Create(RemoteMcpServerOptions options, ToolRegistry registry) =>
        new Adapter(new RemoteMcpServer(options, registry, loggerFactory, time));

    private sealed class Adapter(RemoteMcpServer server) : IRemoteMcpServer
    {
        public Task StartAsync(CancellationToken cancellationToken) => server.StartAsync(cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken) => server.StopAsync(cancellationToken);

        public ValueTask DisposeAsync() => server.DisposeAsync();
    }
}
