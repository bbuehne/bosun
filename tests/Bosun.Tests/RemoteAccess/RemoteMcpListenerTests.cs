using Bosun.Configuration;
using Bosun.Health;
using Bosun.Remote.Mcp;
using Bosun.Remote.Tools;
using Bosun.RemoteAccess;
using Bosun.Tests.Configuration.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bosun.Tests.RemoteAccess;

/// <summary>
/// bs-4xw.21 / ADR-024: <see cref="RemoteMcpListener"/> starts the MCP listener only when
/// <c>[remote_sessions] enabled = true</c>, follows config reloads, reports every failure through app health,
/// and never throws out of startup. Every server here is a fake from a fake factory: no test opens a socket,
/// reaches the tunnel, starts Claude Code, opens a pseudo console, launches wt.exe or touches
/// <c>%LOCALAPPDATA%\Bosun\</c>. The real <see cref="AppHealthService"/> is used so what is asserted is
/// what the banner would read.
/// </summary>
public sealed class RemoteMcpListenerTests : IDisposable
{
    private const string Area = @"C:\Development";

    // A host with nothing mounted: a host edit is a reload that does not touch [remote_sessions].
    private const string HostToml = """
        [hosts.nas]
        display_name  = "NAS"
        hostname      = "nas.example.internal"
        port          = 22
        user          = "someuser"
        identity_file = "~/.ssh/id_ed25519"

          [hosts.nas.mount]
          mode = "none"

          [hosts.nas.probe]
          interval_seconds = 0
          deep_probe       = false
        """;

    private readonly AppHealthService _health = new(new FakeTimeProvider());
    private readonly FakeFactory _factory = new();
    private readonly FakeTimeProvider _time = new();
    private readonly FakeStore _store;
    private readonly RemoteMcpListener _listener;

    public RemoteMcpListenerTests()
    {
        _store = new FakeStore(Wrap(Enabled()));
        _listener = Create(() => _store);
    }

    public void Dispose() => _health.Dispose();

    // ---------------------------------------------------------------------------------------------
    // helpers
    // ---------------------------------------------------------------------------------------------

    private RemoteMcpListener Create(Func<IHostConfigStore?> accessor) =>
        new(accessor, _factory, _health, NullLogger<RemoteMcpListener>.Instance, _time);

    private static RemoteSessionsConfig Enabled() => new()
    {
        Enabled = true,
        DevelopmentArea = Area,
        ListenPort = 47821,
        TunnelHostname = "bosun.example.com",
        AccessTeamDomain = "yourteam.cloudflareaccess.com",
        AccessAudience = "aud-tag",
        AllowedEmail = "you@example.com",
    };

    private static BosunConfig Wrap(RemoteSessionsConfig remote) => new()
    {
        Global = new GlobalConfig(),
        Hosts = new Dictionary<string, HostConfig>(),
        RemoteSessions = remote,
    };

    private HealthIssue? Issue =>
        _health.Current.Issues.SingleOrDefault(i => i.Code == HealthIssueCodes.RemoteListenerFailed);

    // ---------------------------------------------------------------------------------------------
    // enabled / disabled
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Disabled_BuildsNothing_StartsNothing_AndReportsNothing()
    {
        _store.Current = Wrap(Enabled() with { Enabled = false });

        await _listener.StartAsync(CancellationToken.None);

        Assert.Empty(_factory.Created);
        Assert.False(_listener.IsListening);
        Assert.Null(Issue);
        Assert.True(_health.Current.IsOk);
    }

    [Fact]
    public async Task NoRemoteSessionsTable_AtAll_BuildsNothing()
    {
        _store.Current = Wrap(new RemoteSessionsConfig());

        await _listener.StartAsync(CancellationToken.None);

        Assert.Empty(_factory.Created);
        Assert.Null(Issue);
    }

    [Fact]
    public async Task Enabled_StartsOneServer_WithTheConfiguredOptions_AndNoIssue()
    {
        _store.Current = Wrap(Enabled() with { ListenPort = 50123, ServiceTokenClientId = "cid.access" });

        await _listener.StartAsync(CancellationToken.None);

        var created = Assert.Single(_factory.Created);
        Assert.Equal(1, created.Server.StartCalls);
        Assert.True(_listener.IsListening);
        Assert.Equal(50123, created.Options.Port);
        Assert.Equal("bosun.example.com", created.Options.TunnelHostname);
        Assert.Equal("yourteam.cloudflareaccess.com", created.Options.AccessTeamDomain);
        Assert.Equal("aud-tag", created.Options.AccessAudience);
        Assert.Equal("you@example.com", created.Options.AllowedEmail);
        Assert.Equal("cid.access", created.Options.AllowedServiceTokenClientId);
        Assert.NotNull(created.Registry);
        Assert.Null(Issue);
    }

    // ---------------------------------------------------------------------------------------------
    // failure paths: nothing binds, health says why, nothing throws
    // ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative\\folder")]
    [InlineData("\\\\server\\share\\dev")]
    [InlineData("C:\\")]
    public async Task UnusableDevelopmentArea_DoesNotBind_AndReportsAHealthIssue(string? area)
    {
        _store.Current = Wrap(Enabled() with { DevelopmentArea = area });

        await _listener.StartAsync(CancellationToken.None);

        Assert.Empty(_factory.Created);
        Assert.False(_listener.IsListening);
        var issue = Assert.IsType<HealthIssue>(Issue);
        Assert.Equal(HealthLevel.Degraded, issue.Severity);
        Assert.Contains("development_area", issue.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidOptions_DoNotBind_AndReportAHealthIssue()
    {
        // The validator keeps this out of a loaded config; the listener must still refuse it itself.
        _store.Current = Wrap(Enabled() with { TunnelHostname = "https://nope" });

        await _listener.StartAsync(CancellationToken.None);

        Assert.Empty(_factory.Created);
        Assert.Contains("TunnelHostname", Assert.IsType<HealthIssue>(Issue).Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APortThatIsTaken_DoesNotThrow_DisposesTheServer_AndReportsTheReason()
    {
        _factory.StartFailure = new IOException("Failed to bind to address http://127.0.0.1:47821: address already in use.");

        await _listener.StartAsync(CancellationToken.None);

        var created = Assert.Single(_factory.Created);
        Assert.True(created.Server.Disposed);
        Assert.False(_listener.IsListening);
        var issue = Assert.IsType<HealthIssue>(Issue);
        Assert.Equal(HealthLevel.Degraded, issue.Severity);
        Assert.Contains("already in use", issue.Detail, StringComparison.Ordinal);
        Assert.Contains("47821", issue.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFactoryThatThrows_DoesNotThrow_AndReportsAHealthIssue()
    {
        _factory.CreateFailure = new InvalidOperationException("the options are invalid");

        await _listener.StartAsync(CancellationToken.None);

        Assert.False(_listener.IsListening);
        Assert.Contains("the options are invalid", Assert.IsType<HealthIssue>(Issue).Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStoreAccessorThatThrows_DoesNotThrow_AndStartsNothing()
    {
        var listener = Create(() => throw new InvalidOperationException("config store could not be built"));

        await listener.StartAsync(CancellationToken.None);
        await listener.StopAsync(CancellationToken.None);

        Assert.Empty(_factory.Created);
        Assert.Null(Issue);
    }

    [Fact]
    public async Task AConfigThatNeverLoaded_StartsNothing_AndAddsNoIssueOfItsOwn()
    {
        // startup.config-invalid already says so; a second issue here would be noise.
        var listener = Create(() => null);

        await listener.StartAsync(CancellationToken.None);

        Assert.Empty(_factory.Created);
        Assert.Null(Issue);
    }

    [Fact]
    public async Task ACancelledStart_DisposesTheServer_AndIsNotReportedAsAFailure()
    {
        using var cts = new CancellationTokenSource();
        _factory.OnStart = () =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        };

        await _listener.StartAsync(cts.Token);

        Assert.True(Assert.Single(_factory.Created).Server.Disposed);
        Assert.False(_listener.IsListening);
        Assert.Null(Issue);
    }

    // ---------------------------------------------------------------------------------------------
    // health clears
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ASuccessfulStart_ClearsThePreviousFailure()
    {
        _factory.StartFailure = new IOException("address already in use");
        await _listener.StartAsync(CancellationToken.None);
        Assert.NotNull(Issue);

        _factory.StartFailure = null;
        _store.Raise(Wrap(Enabled() with { ListenPort = 50123 }));

        Assert.Null(Issue);
        Assert.True(_listener.IsListening);
        Assert.True(_health.Current.IsOk);
    }

    [Fact]
    public async Task SwitchingTheFeatureOff_ClearsTheFailure()
    {
        _factory.StartFailure = new IOException("address already in use");
        await _listener.StartAsync(CancellationToken.None);
        Assert.NotNull(Issue);

        _store.Raise(Wrap(Enabled() with { Enabled = false }));

        Assert.Null(Issue);
        Assert.False(_listener.IsListening);
    }

    [Fact]
    public async Task AFailureThatRepeats_KeepsOneIssue()
    {
        _factory.StartFailure = new IOException("address already in use");
        await _listener.StartAsync(CancellationToken.None);

        _store.Raise(Wrap(Enabled() with { ListenPort = 50123 }));
        _store.Raise(Wrap(Enabled() with { ListenPort = 50124 }));

        Assert.Single(_health.Current.Issues, i => i.Code == HealthIssueCodes.RemoteListenerFailed);
    }

    // ---------------------------------------------------------------------------------------------
    // reloads
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Reload_EnablingTheFeature_StartsTheListener()
    {
        _store.Current = Wrap(Enabled() with { Enabled = false });
        await _listener.StartAsync(CancellationToken.None);
        Assert.Empty(_factory.Created);

        _store.Raise(Wrap(Enabled()));

        Assert.Single(_factory.Created);
        Assert.True(_listener.IsListening);
    }

    [Fact]
    public async Task Reload_DisablingTheFeature_StopsAndDisposesTheListener()
    {
        await _listener.StartAsync(CancellationToken.None);
        var server = Assert.Single(_factory.Created).Server;

        _store.Raise(Wrap(Enabled() with { Enabled = false }));

        Assert.Equal(1, server.StopCalls);
        Assert.True(server.Disposed);
        Assert.False(_listener.IsListening);
        Assert.Single(_factory.Created);
    }

    [Fact]
    public async Task Reload_ChangingTheTable_RestartsTheListener_WithTheNewSettings_StoppingTheOldFirst()
    {
        await _listener.StartAsync(CancellationToken.None);
        var first = _factory.Created[0].Server;

        _store.Raise(Wrap(Enabled() with { ListenPort = 50123 }));

        Assert.Equal(2, _factory.Created.Count);
        Assert.True(first.Disposed);
        Assert.Equal(50123, _factory.Created[1].Options.Port);
        Assert.True(_listener.IsListening);
        // The old one was stopped before the new one was started: two listeners never overlap.
        Assert.Equal(["start 1", "stop 1", "start 2"], _factory.Events);
    }

    [Fact]
    public async Task Reload_ThatLeavesTheTableAlone_DoesNotRestartTheListener()
    {
        // A host edit raises ConfigChanged too. It must not bounce the listener (and drop its sessions).
        await _listener.StartAsync(CancellationToken.None);

        var withAHost = ConfigParser.Parse(HostToml) with { RemoteSessions = Enabled() };
        _store.Raise(withAHost);

        Assert.Single(_factory.Created);
        Assert.Equal(0, _factory.Created[0].Server.StopCalls);
        Assert.True(_listener.IsListening);
    }

    [Fact]
    public async Task Reload_ToAnEnabledConfigThatCannotStart_StopsTheRunningListener_AndReportsIt()
    {
        // A config that cannot start must not leave the old, differently configured listener answering.
        await _listener.StartAsync(CancellationToken.None);
        var first = _factory.Created[0].Server;

        _store.Raise(Wrap(Enabled() with { DevelopmentArea = "relative\\folder" }));

        Assert.True(first.Disposed);
        Assert.False(_listener.IsListening);
        Assert.NotNull(Issue);
        Assert.Single(_factory.Created);
    }

    [Fact]
    public async Task AFailedStart_IsRetriedOnTheNextReload_EvenWhenTheTableIsUnchanged()
    {
        // The port was taken at startup and has since been freed; saving anything in hosts.toml is enough.
        _factory.StartFailure = new IOException("address already in use");
        await _listener.StartAsync(CancellationToken.None);
        Assert.NotNull(Issue);

        _factory.StartFailure = null;
        _store.Raise(Wrap(Enabled()));

        Assert.Equal(2, _factory.Created.Count);
        Assert.True(_listener.IsListening);
        Assert.Null(Issue);
    }

    [Fact]
    public async Task Reload_AppliesTheLatestConfig_EvenWhenAnEarlierStartIsStillRunning()
    {
        // Applications are serialised and each reads the store's Current when it runs. A slow first start
        // must not let a stale config win over a later one.
        var release = new TaskCompletionSource();
        _factory.StartGate = release.Task;
        _store.Current = Wrap(Enabled() with { ListenPort = 50001 });
        var starting = _listener.StartAsync(CancellationToken.None);
        Assert.False(starting.IsCompleted);

        _store.Raise(Wrap(Enabled() with { ListenPort = 50002 }));
        release.SetResult();
        await starting;

        // The reload raised mid-start is queued behind the first start, and resumes on the thread
        // pool once that start releases the listener -- possibly after 'await starting' returns.
        // Wait (bounded) for it to finish before asserting (bs-tgqr). The first server is stopped
        // before the second is created, so IsListening with two created means the second is up.
        await WaitUntilAsync(() => _factory.Created.Count == 2 && _listener.IsListening);

        Assert.Equal(2, _factory.Created.Count);
        Assert.Equal(50002, _factory.Created[^1].Options.Port);
        Assert.True(_factory.Created[0].Server.Disposed);
        Assert.False(_factory.Created[^1].Server.Disposed);
        Assert.True(_listener.IsListening);
    }

    // ---------------------------------------------------------------------------------------------
    // shutdown
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task StopAsync_StopsAndDisposesTheListener()
    {
        await _listener.StartAsync(CancellationToken.None);
        var server = _factory.Created[0].Server;

        await _listener.StopAsync(CancellationToken.None);

        Assert.Equal(1, server.StopCalls);
        Assert.True(server.Disposed);
        Assert.False(_listener.IsListening);
    }

    [Fact]
    public async Task AfterStopAsync_AReloadStartsNothing()
    {
        await _listener.StartAsync(CancellationToken.None);
        await _listener.StopAsync(CancellationToken.None);

        _store.Raise(Wrap(Enabled() with { ListenPort = 50123 }));

        Assert.Single(_factory.Created);
        Assert.False(_listener.IsListening);
    }

    [Fact]
    public async Task AServerThatFailsToStop_DoesNotStopShutdownFromFinishing()
    {
        await _listener.StartAsync(CancellationToken.None);
        var server = _factory.Created[0].Server;
        server.StopFailure = new InvalidOperationException("stop failed");

        await _listener.StopAsync(CancellationToken.None);

        Assert.True(server.Disposed);
        Assert.False(_listener.IsListening);
    }

    [Fact]
    public async Task StopAsync_WithAServerThatNeverStops_GivesUpAfterTheListenersOwnLimit()
    {
        await _listener.StartAsync(CancellationToken.None);
        var server = _factory.Created[0].Server;
        server.BlockStop = true;

        // The host's own token is never cancelled here: only the listener's limit can end this.
        var stop = _listener.StopAsync(CancellationToken.None);
        await _time.WhenActiveTimerCountAtLeastAsync(1);
        Assert.False(stop.IsCompleted);

        _time.Advance(RemoteMcpListener.StopLimit);
        await stop.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(server.Disposed);
        Assert.False(_listener.IsListening);
        Assert.True(server.StopWasCancelled);
    }

    [Fact]
    public async Task AnApplyStillStartingWhenShutdownGivesUp_NeverLeavesAListener_AndAQueuedReloadStartsNothing()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _factory.StartGate = release.Task;

        // The fake server is created and enters StartAsync synchronously, then waits on the gate: the
        // listener's apply is now holding its lock mid-start.
        var start = _listener.StartAsync(CancellationToken.None);
        Assert.Equal(1, Assert.Single(_factory.Created).Server.StartCalls);
        Assert.False(start.IsCompleted);

        // A reload is queued behind the start, then shutdown cannot get the gate and gives up.
        _store.Raise(Wrap(Enabled() with { ListenPort = 50123 }));
        var stop = _listener.StopAsync(CancellationToken.None);
        await _time.WhenActiveTimerCountAtLeastAsync(1);
        _time.Advance(RemoteMcpListener.StopLimit);
        await stop.WaitAsync(TimeSpan.FromSeconds(10));

        release.SetResult();
        await start.WaitAsync(TimeSpan.FromSeconds(10));

        var created = Assert.Single(_factory.Created);
        Assert.True(created.Server.Disposed);
        Assert.False(_listener.IsListening);
    }

    [Fact]
    public async Task AReloadWhoseOldServerNeverStops_IsCutOffAfterTheLimit_AndTheNewTableStarts()
    {
        await _listener.StartAsync(CancellationToken.None);
        var first = _factory.Created[0].Server;
        first.BlockStop = true;

        _store.Raise(Wrap(Enabled() with { ListenPort = 50123 }));
        await _time.WhenActiveTimerCountAtLeastAsync(1);
        _time.Advance(RemoteMcpListener.StopLimit);

        await WaitUntilAsync(() => _factory.Created.Count == 2 && _listener.IsListening);
        Assert.True(first.Disposed);
        Assert.Equal(50123, _factory.Created[1].Options.Port);
    }

    [Fact]
    public async Task StopAsync_WhenNothingWasEverStarted_IsHarmless()
    {
        _store.Current = Wrap(Enabled() with { Enabled = false });
        await _listener.StartAsync(CancellationToken.None);

        await _listener.StopAsync(CancellationToken.None);
        await _listener.StopAsync(CancellationToken.None);

        Assert.Empty(_factory.Created);
    }

    // ---------------------------------------------------------------------------------------------
    // fakes
    // ---------------------------------------------------------------------------------------------

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The listener did not reach the expected state within 10 seconds.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class FakeStore(BosunConfig initial) : IHostConfigStore
    {
        public BosunConfig Current { get; set; } = initial;

        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged;

#pragma warning disable CS0067 // never raised: these tests only model successful reloads
        public event EventHandler<ConfigReloadFailedEventArgs>? ConfigReloadFailed;
#pragma warning restore CS0067

        public void Raise(BosunConfig config)
        {
            Current = config;
            ConfigChanged?.Invoke(this, new ConfigChangedEventArgs(config));
        }
    }

    private sealed class FakeServer(FakeFactory owner, int number) : IRemoteMcpServer
    {
        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }
        public bool Disposed { get; private set; }
        public Exception? StopFailure { get; set; }
        public bool BlockStop { get; set; }
        public bool StopWasCancelled { get; private set; }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            StartCalls++;
            owner.Events.Add($"start {number}");
            if (owner.StartGate is { } gate)
            {
                await gate.ConfigureAwait(false);
            }

            owner.OnStart?.Invoke();
            if (owner.StartFailure is { } failure)
            {
                throw failure;
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            StopCalls++;
            owner.Events.Add($"stop {number}");
            if (BlockStop)
            {
                // Models a request that never finishes: only the token ends the stop.
                var never = new TaskCompletionSource();
                await using var registration = cancellationToken.Register(() =>
                {
                    StopWasCancelled = true;
                    never.TrySetCanceled(cancellationToken);
                });
                await never.Task.ConfigureAwait(false);
            }

            if (StopFailure is { } failure)
            {
                throw failure;
            }
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeFactory : IRemoteMcpServerFactory
    {
        public List<(RemoteMcpServerOptions Options, ToolRegistry Registry, FakeServer Server)> Created { get; } = [];
        public List<string> Events { get; } = [];
        public Exception? CreateFailure { get; set; }
        public Exception? StartFailure { get; set; }
        public Task? StartGate { get; set; }
        public Action? OnStart { get; set; }

        public IRemoteMcpServer Create(RemoteMcpServerOptions options, ToolRegistry registry)
        {
            if (CreateFailure is { } failure)
            {
                throw failure;
            }

            var server = new FakeServer(this, Created.Count + 1);
            Created.Add((options, registry, server));
            return server;
        }
    }
}
