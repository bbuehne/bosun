using System.Net;
using Bosun.Remote.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;

namespace Bosun.Remote.Mcp;

/// <summary>
/// The MCP listener (ADR-024, bs-4xw.10): Kestrel on <b>127.0.0.1 only</b>, the <see cref="RequestGate"/>
/// in front of everything, and the SDK's streamable HTTP endpoint at <see cref="McpPath"/>. cloudflared
/// connects to it; nothing else is expected to.
///
/// Safety properties:
/// <list type="bullet">
/// <item>Options are validated first; invalid options throw before anything is built or bound.</item>
/// <item>The only listener is <c>IPAddress.Loopback</c>. The host's configuration sources are cleared,
/// so neither <c>ASPNETCORE_URLS</c>, nor an <c>appsettings.json</c> <c>Kestrel</c> section, nor the
/// command line can add another endpoint. The environment name is also fixed to Production rather than
/// read from <c>ASPNETCORE_ENVIRONMENT</c> or <c>DOTNET_ENVIRONMENT</c>, so a Development setting on the
/// machine cannot switch on Development-only behaviour in a listener that faces the internet (bs-4xw.24). After
/// start, every address the server reports is checked and a non-loopback one stops the server and
/// throws.</item>
/// <item>The SDK runs stateless, set explicitly rather than relied on as the default (the default of
/// ModelContextProtocol.AspNetCore 2.4.1 is stateless, but a later version may change it): no session
/// table, no GET/DELETE endpoints.</item>
/// <item>Only <see cref="ToolRegistry"/> tools are exposed.</item>
/// </list>
/// This type does not mount or unmount anything and does not read Bosun's settings; the app starts it
/// (bs-4xw.21).
/// </summary>
public sealed class RemoteMcpServer : IAsyncDisposable
{
    public const string McpPath = "/mcp";

    private readonly RemoteMcpServerOptions _options;
    private readonly ToolRegistry _registry;
    private readonly IAccessTokenVerifier _verifier;
    private readonly TimeProvider? _time;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly IDisposable? _ownedResource;
    private WebApplication? _app;
    private IReadOnlyList<IPEndPoint> _bound = [];

    /// <summary>The production server: verifies tokens against the team's published keys over HTTPS.</summary>
    public RemoteMcpServer(RemoteMcpServerOptions options, ToolRegistry registry, ILoggerFactory loggerFactory, TimeProvider time)
        : this(options, registry, loggerFactory, CreateProductionVerifier(options, loggerFactory, time, out var owned), time)
    {
        _ownedResource = owned;
    }

    /// <summary>For callers (and tests) that supply their own token verifier.</summary>
    public RemoteMcpServer(
        RemoteMcpServerOptions options, ToolRegistry registry, ILoggerFactory loggerFactory, IAccessTokenVerifier verifier, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(verifier);
        _options = options;
        _registry = registry;
        _loggerFactory = loggerFactory;
        _verifier = verifier;
        _time = time;
        _logger = loggerFactory.CreateLogger<RemoteMcpServer>();
    }

    /// <summary>The loopback endpoints the server is listening on. Empty until started.</summary>
    public IReadOnlyList<IPEndPoint> BoundEndpoints => _bound;

    public bool IsRunning => _app is not null;

    /// <exception cref="InvalidOperationException">The options are invalid, or the server is already started.</exception>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_app is not null)
        {
            throw new InvalidOperationException("The MCP server is already started.");
        }

        ThrowIfInvalid(_options);

        var app = Build(_options, _registry, _verifier, _loggerFactory, builder =>
        {
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.AddServerHeader = false;
                kestrel.Listen(IPAddress.Loopback, _options.Port);
            });
        }, _time);

        try
        {
            await app.StartAsync(cancellationToken).ConfigureAwait(false);

            var addresses = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
                .Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
            var bound = new List<IPEndPoint>();
            foreach (var address in addresses)
            {
                if (!TryParseLoopbackEndpoint(address, out var endpoint))
                {
                    throw new InvalidOperationException($"The MCP server bound to a non-loopback address ({address}); stopping.");
                }

                bound.Add(endpoint);
            }

            if (bound.Count == 0)
            {
                throw new InvalidOperationException("The MCP server reported no listening address; stopping.");
            }

            _bound = bound;
            _app = app;
            _logger.LogInformation("Remote MCP listening on {Endpoints}.", string.Join(", ", bound));
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        var app = _app;
        if (app is null)
        {
            return;
        }

        _app = null;
        _bound = [];
        try
        {
            await app.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _ownedResource?.Dispose();
    }

    internal static void ThrowIfInvalid(RemoteMcpServerOptions options)
    {
        var problems = options.Validate();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException("The remote MCP options are invalid: " + string.Join(" ", problems));
        }
    }

    /// <summary>
    /// Builds the pipeline without choosing a transport. <paramref name="configureServer"/> picks
    /// Kestrel (production) or TestServer (tests); the rest, including the gate, is identical.
    /// </summary>
    internal static WebApplication Build(
        RemoteMcpServerOptions options,
        ToolRegistry registry,
        IAccessTokenVerifier verifier,
        ILoggerFactory loggerFactory,
        Action<WebApplicationBuilder> configureServer,
        TimeProvider? time = null)
    {
        ThrowIfInvalid(options);

        // The environment name is passed in, not read from the machine: an explicit option wins over
        // ASPNETCORE_ENVIRONMENT / DOTNET_ENVIRONMENT, and Development turns on Development-only behaviour.
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production,
            Args = [],
        });

        // Nothing outside this method may add an endpoint or change a setting: drop environment
        // variables, appsettings files and the command line from the host configuration.
        ((IConfigurationBuilder)builder.Configuration).Sources.Clear();

        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(loggerFactory);

        var adapter = new McpToolAdapter(registry, loggerFactory.CreateLogger("Bosun.Remote.Mcp.Tools"));
        builder.Services
            .AddMcpServer(server =>
            {
                server.ServerInfo = new() { Name = "Bosun", Version = typeof(RemoteMcpServer).Assembly.GetName().Version?.ToString() ?? "0" };
            })
            .WithHttpTransport(transport => transport.SessionMode = HttpServerSessionMode.Stateless)
            .WithListToolsHandler((_, _) => ValueTask.FromResult(adapter.List()))
            .WithCallToolHandler((context, ct) => adapter.CallAsync(context.Params, ct));

        configureServer(builder);

        var app = builder.Build();

        var gateLogger = loggerFactory.CreateLogger("Bosun.Remote.Mcp.Gate");
        app.Use(next => new RequestGate(next, options, verifier, gateLogger, time).InvokeAsync);
        app.MapMcp(McpPath);
        return app;
    }

    private static bool TryParseLoopbackEndpoint(string address, out IPEndPoint endpoint)
    {
        endpoint = null!;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || !IPAddress.TryParse(uri.Host, out var ip)
            || !ip.Equals(IPAddress.Loopback))
        {
            return false;
        }

        endpoint = new IPEndPoint(ip, uri.Port);
        return true;
    }

    private static IAccessTokenVerifier CreateProductionVerifier(
        RemoteMcpServerOptions options, ILoggerFactory loggerFactory, TimeProvider time, out IDisposable owned)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(time);
        ThrowIfInvalid(options);

        var keys = new CloudflareAccessKeySource(
            options.CertsUri, new HttpClient(), time, loggerFactory.CreateLogger<CloudflareAccessKeySource>(), ownsHttpClient: true);
        owned = keys;
        return new AccessTokenVerifier(options, keys, time, loggerFactory.CreateLogger<AccessTokenVerifier>());
    }
}
