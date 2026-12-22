using Bosun.Configuration;
using Bosun.Health;
using Bosun.Remote;
using Bosun.Remote.Tools;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bosun.RemoteAccess;

/// <summary>
/// Starts the remote MCP listener when <c>[remote_sessions] enabled = true</c> and keeps it in step with
/// <c>hosts.toml</c> (ADR-024, bs-4xw.21). It is a hosted service of its own, registered after
/// <c>StartupOrchestrator</c>: it needs only the loaded config, not rclone or the supervisor, and a
/// failure here must never touch mounts.
/// </summary>
/// <remarks>
/// <para>
/// <b>Never throws out of startup, never binds on a doubt.</b> Anything that goes wrong -- the
/// development area is unusable, the options do not validate, the port is taken, the server throws --
/// leaves nothing listening, is logged, and is shown as the <c>remote.listener-failed</c> health issue
/// (Degraded: mounts, Terminal profiles and the rest of Bosun are unaffected). The issue clears when a
/// start succeeds, and when the feature is switched off. If the config never loaded
/// (<c>startup.config-invalid</c>), there is nothing to read, so nothing starts and nothing more is
/// reported here.
/// </para>
/// <para>
/// <b>Reloads.</b> The service follows <see cref="IHostConfigStore.ConfigChanged"/>. When the
/// <c>[remote_sessions]</c> table differs from the one it last applied, it stops the running listener and
/// applies the new table: off means stopped, on means a fresh start. A reload that leaves the table
/// as it was does nothing, so editing a host does not restart the listener. After a failed start the
/// "last applied" table is forgotten, so the next successful reload of any kind tries again (a port
/// freed since the last attempt starts working without a Bosun restart). A reload that fails to load is
/// not a <c>ConfigChanged</c>: the previous listener keeps running, like the rest of Bosun.
/// Applications are serialised and always read <see cref="IHostConfigStore.Current"/> when they run, so
/// the latest config wins however the events interleave.
/// </para>
/// <para>
/// <b>Shutdown is bounded on its own.</b> The host gives every hosted service one shared exit budget (5 s),
/// and this service stops first, so a request that never finishes must not be allowed to spend all of it
/// before the supervisor and rclone stop. Stopping the listener, whether on shutdown or on a reload,
/// is limited to <see cref="StopLimit"/>; after that the server is cut off and disposed. Shutdown
/// also marks the service stopped before it waits for anything, so an apply that was queued behind a
/// stop that timed out can never start a listener, and an apply already running is cancelled and, if its
/// server did come up, stops it again.
/// </para>
/// <para>
/// Only <see cref="IRemoteMcpServerFactory"/> can build a server, so a test that supplies a fake factory
/// never opens a socket. This type does not mount or unmount anything.
/// </para>
/// </remarks>
public sealed class RemoteMcpListener : IHostedService
{
    private readonly Func<IHostConfigStore?> _storeAccessor;
    private readonly IRemoteMcpServerFactory _factory;
    private readonly IAppHealthReporter _health;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();

    private IHostConfigStore? _store;
    private IRemoteMcpServer? _server;
    private RemoteSessionsConfig? _applied;
    private volatile bool _stopped;

    /// <summary>
    /// How long stopping the listener may take. Short on purpose: it is the first thing to stop on exit, and
    /// the supervisor and rclone share the rest of the host's 5 s budget.
    /// </summary>
    public static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(1);

    /// <param name="storeAccessor">
    /// Returns the config store, or null when the config did not load. Called once, from
    /// <see cref="StartAsync"/>; an exception from it counts as null.
    /// </param>
    public RemoteMcpListener(
        Func<IHostConfigStore?> storeAccessor,
        IRemoteMcpServerFactory factory,
        IAppHealthReporter health,
        ILogger<RemoteMcpListener> logger,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(storeAccessor);
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(health);
        ArgumentNullException.ThrowIfNull(logger);
        _storeAccessor = storeAccessor;
        _factory = factory;
        _health = health;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>True while a started listener is bound. For tests and diagnostics.</summary>
    public bool IsListening => _server is not null;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            _store = _storeAccessor();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not get the configuration store; the remote listener is not started");
            return;
        }

        if (_store is null)
        {
            _logger.LogInformation("The configuration did not load; the remote listener is not started");
            return;
        }

        _store.ConfigChanged += OnConfigChanged;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        await ApplyAsync(linked.Token).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Marked before anything is awaited: if the wait below gives up, an apply queued on the gate must
        // still find the service stopped and start nothing.
        _stopped = true;
        _shutdown.Cancel();
        if (_store is not null)
        {
            _store.ConfigChanged -= OnConfigChanged;
        }

        using var limit = new CancellationTokenSource(StopLimit, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning(
                "Gave up waiting to stop the remote listener (limit {Limit}); it will stop itself when the pending change ends",
                StopLimit);
            return;
        }

        try
        {
            await StopServerAsync(linked.Token).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ConfigChanged is raised on whichever thread reloaded the file, and a handler must not block it:
    // the work is queued, and ApplyAsync reads Current when it runs.
    private void OnConfigChanged(object? sender, ConfigChangedEventArgs e) =>
        _ = ApplyAsync(_shutdown.Token);

    /// <summary>Brings the listener in line with the store's current <c>[remote_sessions]</c> table.
    /// Never throws.</summary>
    private async Task ApplyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (_stopped)
            {
                return;
            }

            var config = _store!.Current.RemoteSessions;
            if (_applied is not null && config == _applied)
            {
                return;
            }

            _applied = null;
            await StopServerWithinLimitAsync(cancellationToken).ConfigureAwait(false);

            if (!config.Enabled)
            {
                _health.ClearIssue(HealthIssueCodes.RemoteListenerFailed);
                _logger.LogInformation("Remote sessions are off; the remote listener is not running");
                _applied = config;
                return;
            }

            var failure = await TryStartAsync(config, cancellationToken).ConfigureAwait(false);
            if (failure is null && _stopped)
            {
                // Shutdown began while this start was finishing; the server must not outlive it.
                await StopServerWithinLimitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else if (failure is null)
            {
                _health.ClearIssue(HealthIssueCodes.RemoteListenerFailed);
                _applied = config;
            }
            else if (!cancellationToken.IsCancellationRequested)
            {
                ReportFailure(failure);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Applying the remote sessions configuration failed unexpectedly");
            ReportFailure("an unexpected error: " + ex.Message);
        }
        catch (OperationCanceledException)
        {
            // Shutting down while starting; the server (if any) was disposed by TryStartAsync.
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Starts a listener for <paramref name="config"/>. Returns null on success, otherwise the
    /// reason nothing is listening.</summary>
    private async Task<string?> TryStartAsync(RemoteSessionsConfig config, CancellationToken cancellationToken)
    {
        if (!DevelopmentAreaGuard.TryCreate(config.ResolveDevelopmentArea(), out var guard, out var areaProblem))
        {
            return "remote_sessions.development_area cannot be used: " + areaProblem;
        }

        var options = config.ToMcpServerOptions();
        var optionProblems = options.Validate();
        if (optionProblems.Count > 0)
        {
            return "the remote_sessions settings are not usable: " + string.Join(" ", optionProblems);
        }

        IRemoteMcpServer? server = null;
        try
        {
            server = _factory.Create(options, RemoteToolCatalog.Create(guard));
            await server.StartAsync(cancellationToken).ConfigureAwait(false);
            _server = server;
            return null;
        }
        catch (Exception ex)
        {
            if (server is not null)
            {
                await DisposeQuietlyAsync(server).ConfigureAwait(false);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            _logger.LogWarning(ex, "The remote listener could not start on 127.0.0.1:{Port}", options.Port);
            return $"it could not listen on 127.0.0.1:{options.Port}: {ex.Message}";
        }
    }

    private async Task StopServerWithinLimitAsync(CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(StopLimit, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        await StopServerAsync(linked.Token).ConfigureAwait(false);
    }

    private async Task StopServerAsync(CancellationToken cancellationToken)
    {
        var server = _server;
        if (server is null)
        {
            return;
        }

        _server = null;
        try
        {
            await server.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("The remote listener did not stop in time (limit {Limit}); cutting it off", StopLimit);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Stopping the remote listener failed; disposing it");
        }

        await DisposeQuietlyAsync(server).ConfigureAwait(false);
    }

    private async Task DisposeQuietlyAsync(IRemoteMcpServer server)
    {
        try
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Disposing the remote listener failed");
        }
    }

    private void ReportFailure(string reason)
    {
        _logger.LogWarning("The remote listener is not running: {Reason}", reason);
        _health.ReportIssue(
            HealthIssueCodes.RemoteListenerFailed,
            HealthLevel.Degraded,
            "The remote Claude listener did not start",
            $"Remote sessions are switched on but nothing is listening, because {reason}. Mounts, Terminal " +
            "profiles and everything else in Bosun are unaffected. Fix [remote_sessions] in hosts.toml (or free " +
            "the port); Bosun tries again the next time hosts.toml is reloaded, or when Bosun restarts.");
    }
}
