using Bosun.Configuration;
using Bosun.Health;
using Bosun.Remote.Mcp;
using Bosun.Remote.Tools;
using Bosun.RemoteAccess;
using Bosun.Tests.Configuration.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bosun.Tests.RemoteAccess.Independent;

/// <summary>
/// Independent test-author pass for bs-4xw.21: <see cref="RemoteMcpListener"/>, the hosted service
/// that starts the remote MCP listener. Written from docs/CONFIG-SCHEMA.md "Remote sessions"
/// ("Reloads", "When the listener cannot start") and the ADR-024 bs-4xw.21 addendum.
/// </summary>
/// <remarks>
/// <para>No socket is ever opened: every server comes from <see cref="FakeServerFactory"/>. No
/// tunnel, no Claude Code, no wt.exe. The one real directory is a fresh GUID folder under the temp
/// path, used as a development area that exists, so "usable area" is unambiguous; it is deleted in
/// <see cref="Dispose"/>.</para>
/// <para>The listener reacts to <c>ConfigChanged</c> without the raiser awaiting it, so tests wait on
/// signals the fakes raise (<see cref="Pulse"/>), never on a clock. The 10 s bound only turns a hang
/// into a failure. A "nothing happened" assertion is made after a later, observable change has been
/// applied, since applications are serialised.</para>
/// </remarks>
public sealed class RemoteMcpListenerIndependentTests : IDisposable
{
    private const string RemoteListenerFailed = "remote.listener-failed"; // CONFIG-SCHEMA.md, literally

    private readonly string _tempRoot =
        Path.Combine(Path.GetTempPath(), "bosun-tests", "remote-listener-independent", Guid.NewGuid().ToString("N"));

    private readonly Pulse _pulse = new();
    private readonly FakeServerFactory _factory;
    private readonly RecordingHealth _health;
    private readonly FakeStore _store = new();

    public RemoteMcpListenerIndependentTests()
    {
        Directory.CreateDirectory(_tempRoot);
        _factory = new FakeServerFactory(_pulse);
        _health = new RecordingHealth(_pulse);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    // =====================================================================================
    // Helpers
    // =====================================================================================

    private RemoteSessionsConfig Valid(int port = 47900) => new()
    {
        Enabled = true,
        DevelopmentArea = _tempRoot,
        ListenPort = port,
        TunnelHostname = "bosun.example.com",
        AccessTeamDomain = "yourteam.cloudflareaccess.com",
        AccessAudience = "aud-tag-0123",
        AllowedEmail = "you@example.com",
        ServiceTokenClientId = "0123abcd.access",
    };

    private static int _hostCounter;

    /// <summary>A config with the given table and a host whose display name differs every call, so
    /// two calls never produce equal configs except in the table.</summary>
    private static BosunConfig Config(RemoteSessionsConfig remote)
    {
        var n = Interlocked.Increment(ref _hostCounter);
        var host = new HostConfig
        {
            Key = "jump",
            DisplayName = "Jump " + n,
            Hostname = "jump.example.com",
            Port = 22,
            User = "someuser",
            IdentityFile = "~/.ssh/id_ed25519",
            Mount = new MountConfig { Mode = MountMode.None },
            Session = new SessionConfig(),
            Probe = new ProbeConfig { IntervalSeconds = 0, DeepProbe = false },
        };
        return new BosunConfig
        {
            Global = new GlobalConfig(),
            Hosts = new Dictionary<string, HostConfig> { ["jump"] = host },
            RemoteSessions = remote,
        };
    }

    private RemoteMcpListener NewListener(Func<IHostConfigStore?>? accessor = null) =>
        new(accessor ?? (() => _store), _factory, _health, NullLogger<RemoteMcpListener>.Instance);

    private async Task<RemoteMcpListener> StartedWith(RemoteSessionsConfig remote)
    {
        _store.Set(Config(remote));
        var listener = NewListener();
        await listener.StartAsync(CancellationToken.None);
        return listener;
    }

    private Task Until(Func<bool> condition, string what) => _pulse.Until(condition, what);

    // =====================================================================================
    // Disabled
    // =====================================================================================

    [Fact]
    public async Task Start_Disabled_CreatesNoServer_AndReportsNothing()
    {
        // "Nothing binds when enabled is false, whatever the other keys say." Bug class: the listener
        // keys off "settings present" instead of `enabled`.
        var listener = await StartedWith(Valid() with { Enabled = false });

        Assert.Empty(_factory.Created);
        Assert.False(listener.IsListening);
        Assert.False(_health.IsActive(RemoteListenerFailed));
    }

    [Fact]
    public async Task Start_Disabled_WithUnusableSettings_CreatesNoServer_AndReportsNothing()
    {
        // A disabled table with broken settings is not a failure to start: nothing was asked to
        // start. Bug class: validating or reporting while disabled (a scary tray icon for a
        // switched-off feature).
        var listener = await StartedWith(new RemoteSessionsConfig
        {
            Enabled = false,
            DevelopmentArea = "relative-area",
            ListenPort = 0,
            TunnelHostname = "https://x",
        });

        Assert.Empty(_factory.Created);
        Assert.False(listener.IsListening);
        Assert.False(_health.IsActive(RemoteListenerFailed));
    }

    // =====================================================================================
    // Enabled: success
    // =====================================================================================

    [Fact]
    public async Task Start_EnabledAndValid_StartsExactlyOneServer_WithTheConfiguredOptions()
    {
        // Bug class: options built from the wrong fields or with defaults (port 0, empty host), or
        // a server created but never started.
        var listener = await StartedWith(Valid(port: 51234));

        await Until(() => _factory.LiveCount == 1, "one live server");
        var server = Assert.Single(_factory.Created);
        Assert.Equal(1, server.StartCalls);
        Assert.Equal(51234, server.Options.Port);
        Assert.Equal("bosun.example.com", server.Options.TunnelHostname);
        Assert.Equal("yourteam.cloudflareaccess.com", server.Options.AccessTeamDomain);
        Assert.Equal("aud-tag-0123", server.Options.AccessAudience);
        Assert.Equal("you@example.com", server.Options.AllowedEmail);
        Assert.Equal("0123abcd.access", server.Options.AllowedServiceTokenClientId);
        Assert.True(listener.IsListening);
        Assert.False(_health.IsActive(RemoteListenerFailed));
    }

    // =====================================================================================
    // Enabled: failures never escape startup
    // =====================================================================================

    [Fact]
    public async Task Start_ServerStartThrows_DoesNotThrow_ReportsDegraded_AndDisposesTheServer()
    {
        // "the port is taken ... nothing listens, the reason is logged, and Bosun shows the Degraded
        // health issue remote.listener-failed". Bug classes: an exception out of StartAsync (the
        // host aborts and takes mounts down with it), no health issue (silent failure), the issue at
        // Faulted, the reason missing, or the half-built server not disposed (a leaked Kestrel).
        _factory.StartFailure = _ => new IOException("sentinel: address already in use");

        var listener = await StartedWith(Valid());

        await Until(() => _health.IsActive(RemoteListenerFailed), "the failure issue");
        var issue = _health.Get(RemoteListenerFailed)!;
        Assert.Equal(HealthLevel.Degraded, issue.Severity);
        Assert.Contains("sentinel: address already in use", issue.Title + " " + issue.Detail, StringComparison.Ordinal);
        Assert.False(listener.IsListening);
        Assert.Equal(0, _factory.LiveCount);
        var server = Assert.Single(_factory.Created);
        Assert.True(server.DisposeCalls >= 1, "a server whose start failed must be disposed");
    }

    [Fact]
    public async Task Start_FactoryCreateThrows_DoesNotThrow_AndReportsDegraded()
    {
        // "the server throws" covers construction as well as binding.
        _factory.CreateFailure = _ => new InvalidOperationException("sentinel: cannot build");

        var listener = await StartedWith(Valid());

        await Until(() => _health.IsActive(RemoteListenerFailed), "the failure issue");
        Assert.Equal(HealthLevel.Degraded, _health.Get(RemoteListenerFailed)!.Severity);
        Assert.False(listener.IsListening);
    }

    [Fact]
    public async Task Start_ServerThrowsOperationCanceled_WithoutShutdown_IsAFailure_NotAnEscape()
    {
        // A TaskCanceledException from inside the server (a timeout, not Bosun shutting down).
        // Bug class: `catch (Exception) when (ex is not OperationCanceledException)` letting it
        // escape StartAsync, or swallowing it with no health issue.
        _factory.StartFailure = _ => new TaskCanceledException("sentinel: internal timeout");

        var listener = NewListener();
        _store.Set(Config(Valid()));
        var ex = await Record.ExceptionAsync(() => listener.StartAsync(CancellationToken.None));

        Assert.Null(ex);
        await Until(() => _health.IsActive(RemoteListenerFailed), "the failure issue");
        Assert.False(listener.IsListening);
    }

    [Theory]
    [InlineData("relative-area")]
    [InlineData(@"relative\area")]
    [InlineData(@"C:\")]
    public async Task Start_UnusableDevelopmentArea_StartsNothing_AndReportsDegraded(string area)
    {
        // A relative path or a whole drive is refused as an area (ADR-024 bs-4xw.16 addendum), and
        // validation does not check it (only "not blank"), so this reaches the listener. Bug class:
        // a listener that serves tools rooted at a refused area, or that throws building the guard.
        var listener = await StartedWith(Valid() with { DevelopmentArea = area });

        await Until(() => _health.IsActive(RemoteListenerFailed), "the failure issue");
        Assert.Equal(HealthLevel.Degraded, _health.Get(RemoteListenerFailed)!.Severity);
        Assert.False(listener.IsListening);
        Assert.Equal(0, _factory.LiveCount);
        Assert.All(_factory.Created, s => Assert.Equal(0, s.StartCalls));
    }

    [Fact]
    public async Task Start_StoreAccessorThrows_DoesNotThrow_AndStartsNothing()
    {
        // "It never throws out of startup." Bug class: an exception from resolving the store (the
        // config failed to load) aborting the host.
        var listener = NewListener(() => throw new InvalidOperationException("sentinel: no config"));

        var ex = await Record.ExceptionAsync(() => listener.StartAsync(CancellationToken.None));

        Assert.Null(ex);
        Assert.Empty(_factory.Created);
        Assert.False(listener.IsListening);
    }

    [Fact]
    public async Task Start_NoStore_DoesNotThrow_AndStartsNothing()
    {
        var listener = NewListener(() => null);

        var ex = await Record.ExceptionAsync(() => listener.StartAsync(CancellationToken.None));

        Assert.Null(ex);
        Assert.Empty(_factory.Created);
    }

    // =====================================================================================
    // Retry and clearing
    // =====================================================================================

    [Fact]
    public async Task AfterFailedStart_AReloadWithTheSameTable_TriesAgain_AndClearsTheIssueOnSuccess()
    {
        // "Bosun tries again the next time hosts.toml reloads successfully ... The issue clears when a
        // start succeeds." Bug class: the unchanged-table short-circuit also skips retry after a
        // failure, so a port freed later needs a Bosun restart; or the issue is left up after success.
        _factory.StartFailure = index => index == 0 ? new IOException("sentinel: port taken") : null;
        var listener = await StartedWith(Valid());
        await Until(() => _health.IsActive(RemoteListenerFailed), "the first failure");

        _store.Publish(Config(Valid())); // a host edit: same table, new instance

        await Until(() => listener.IsListening, "the retry to start");
        Assert.Equal(2, _factory.Created.Count);
        Assert.False(_health.IsActive(RemoteListenerFailed));
        Assert.Equal(1, _factory.LiveCount);
    }

    [Fact]
    public async Task AfterFailedStart_SwitchingOff_ClearsTheIssue()
    {
        // "The issue clears when ... the feature is switched off." Bug class: a stale Degraded issue
        // for a feature the user turned off.
        _factory.StartFailure = _ => new IOException("sentinel: port taken");
        await StartedWith(Valid());
        await Until(() => _health.IsActive(RemoteListenerFailed), "the failure issue");

        _store.Publish(Config(Valid() with { Enabled = false }));

        await Until(() => !_health.IsActive(RemoteListenerFailed), "the issue to clear");
        Assert.Equal(0, _factory.LiveCount);
    }

    [Fact]
    public async Task AfterFailedStart_ARetryThatFailsAgain_StaysDegraded_AndLeaksNothing()
    {
        // Bug class: the second failure path differs from the first (throws, or forgets to dispose).
        _factory.StartFailure = _ => new IOException("sentinel: port taken");
        var listener = await StartedWith(Valid());
        await Until(() => _factory.Created.Count == 1 && _health.IsActive(RemoteListenerFailed), "the first failure");

        _store.Publish(Config(Valid()));

        await Until(() => _factory.Created.Count == 2 && _factory.Created[1].DisposeCalls >= 1, "the second attempt to be cleaned up");
        Assert.True(_health.IsActive(RemoteListenerFailed));
        Assert.False(listener.IsListening);
        Assert.All(_factory.Created, s => Assert.True(s.DisposeCalls >= 1));
    }

    // =====================================================================================
    // Reloads
    // =====================================================================================

    [Fact]
    public async Task Reload_SwitchedOff_StopsTheRunningServer()
    {
        // "switching enabled off stops it". Bug class: the listener keeps serving after the user
        // turned the way in off.
        var listener = await StartedWith(Valid());
        await Until(() => _factory.LiveCount == 1, "the first server");

        _store.Publish(Config(Valid() with { Enabled = false }));

        await Until(() => _factory.LiveCount == 0, "the server to stop");
        Assert.False(listener.IsListening);
        Assert.Single(_factory.Created);
        Assert.True(_factory.Created[0].DisposeCalls >= 1);
    }

    [Fact]
    public async Task Reload_SettingChanged_RestartsWithTheNewSettings_NeverTwoAtOnce()
    {
        // "an edit to a running listener's settings restarts it". Bug classes: the change ignored
        // (old audience still enforced), or the new server started before the old one is stopped
        // (two binds on one port: the second fails, or both run).
        var listener = await StartedWith(Valid(port: 47900));
        await Until(() => _factory.LiveCount == 1, "the first server");

        _store.Publish(Config(Valid(port: 47901) with { AccessAudience = "aud-tag-rotated" }));

        await Until(() => _factory.Created.Count == 2 && _factory.LiveCount == 1, "the replacement server");
        Assert.True(_factory.Created[0].DisposeCalls >= 1);
        Assert.Equal(47901, _factory.Created[1].Options.Port);
        Assert.Equal("aud-tag-rotated", _factory.Created[1].Options.AccessAudience);
        Assert.Equal(1, _factory.MaxLive);
        Assert.True(listener.IsListening);
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("hostname")]
    [InlineData("team-domain")]
    public async Task Reload_AnyListenerSettingChanged_Restarts(string what)
    {
        // Bug class: a hand-written "did it change" check that compares only some fields (port and
        // enabled), so a rotated identity or audience keeps the old one enforced.
        await StartedWith(Valid());
        await Until(() => _factory.LiveCount == 1, "the first server");
        var changed = what switch
        {
            "identity" => Valid() with { AllowedEmail = "someone-else@example.com" },
            "hostname" => Valid() with { TunnelHostname = "other.example.com" },
            _ => Valid() with { AccessTeamDomain = "otherteam.cloudflareaccess.com" },
        };

        _store.Publish(Config(changed));

        await Until(() => _factory.Created.Count == 2 && _factory.LiveCount == 1, "the replacement server");
        Assert.Equal(changed.ToMcpServerOptions(), _factory.Created[1].Options);
    }

    [Fact]
    public async Task Reload_ToATableThatCannotStart_StopsTheOldServer_AndReports()
    {
        // ADR-024 bs-4xw.21 addendum: "A new table that cannot start leaves the old listener stopped
        // rather than running on the old settings." Bug class: stop-new-before-old ordering inverted
        // into "keep old on failure", so the user believes the new settings are in force.
        _factory.StartFailure = index => index == 1 ? new IOException("sentinel: port taken") : null;
        var listener = await StartedWith(Valid(port: 47900));
        await Until(() => _factory.LiveCount == 1, "the first server");

        _store.Publish(Config(Valid(port: 47901)));

        await Until(() => _health.IsActive(RemoteListenerFailed), "the failure issue");
        Assert.Equal(0, _factory.LiveCount);
        Assert.False(listener.IsListening);
        Assert.True(_factory.Created[0].DisposeCalls >= 1);
    }

    [Fact]
    public async Task Reload_ToAnUnusableDevelopmentArea_StopsTheOldServer_AndReports()
    {
        // Same rule, failing before any server is created.
        var listener = await StartedWith(Valid());
        await Until(() => _factory.LiveCount == 1, "the first server");

        _store.Publish(Config(Valid() with { DevelopmentArea = "relative-area" }));

        await Until(() => _health.IsActive(RemoteListenerFailed), "the failure issue");
        Assert.Equal(0, _factory.LiveCount);
        Assert.False(listener.IsListening);
    }

    [Fact]
    public async Task Reload_HostEditOnly_DoesNotRestart()
    {
        // "A host edit that leaves the table alone does nothing to it." Bug class: restarting on every
        // ConfigChanged (drops the phone's MCP session on each unrelated host save), or comparing the
        // table by reference so a freshly parsed but equal table looks changed.
        var listener = await StartedWith(Valid());
        await Until(() => _factory.LiveCount == 1, "the first server");

        _store.Publish(Config(Valid()));                         // host edit, new but equal table
        _store.Publish(Config(Valid() with { Enabled = false })); // observable marker

        await Until(() => _factory.LiveCount == 0, "the marker change");
        Assert.Single(_factory.Created);
        Assert.Equal(1, _factory.Created[0].StartCalls);
        Assert.False(listener.IsListening);
    }

    [Fact]
    public async Task Reload_SwitchedOffThenOn_StartsAgain()
    {
        // Bug class: a "stopped" latch that the off state sets and nothing clears.
        var listener = await StartedWith(Valid());
        await Until(() => _factory.LiveCount == 1, "the first server");
        _store.Publish(Config(Valid() with { Enabled = false }));
        await Until(() => _factory.LiveCount == 0, "the server to stop");

        _store.Publish(Config(Valid()));

        await Until(() => _factory.LiveCount == 1 && _factory.Created.Count == 2, "a fresh server");
        Assert.True(listener.IsListening);
    }

    [Fact]
    public async Task Reload_OldServerStopThrows_TheNewTableIsStillApplied()
    {
        // Bug class: an exception from stopping the old server aborts the reload, leaving neither the
        // old settings (half-stopped) nor the new ones in force, or escaping onto the reload thread.
        _factory.StopFailure = index => index == 0 ? new InvalidOperationException("sentinel: stop failed") : null;
        var listener = await StartedWith(Valid(port: 47900));
        await Until(() => _factory.LiveCount == 1, "the first server");

        _store.Publish(Config(Valid(port: 47901)));

        await Until(() => _factory.Created.Count == 2 && _factory.Created[1].StartCalls == 1 && listener.IsListening, "the new server");
        Assert.True(_factory.Created[0].DisposeCalls >= 1, "the old server must still be disposed");
        Assert.Equal(47901, _factory.Created[1].Options.Port);
    }

    [Fact]
    public async Task ConcurrentReloads_EndOnTheLatestTable_WithNeverMoreThanOneServerLive()
    {
        // "Applications are serialised and always read Current" (implementation remark) is how the
        // spec's "starts or stops the listener to match [remote_sessions]" survives racing reloads.
        // Bug classes: two servers live at once (double bind), a stale table winning the race, or a
        // server orphaned (started, never stopped) by interleaving.
        _factory.YieldInLifecycle = true;
        var listener = await StartedWith(Valid(port: 40000));
        await Until(() => _factory.LiveCount == 1, "the first server");

        var tables = new[]
        {
            Valid(port: 40001),
            Valid(port: 40002) with { Enabled = false },
            Valid(port: 40003),
            Valid(port: 40004) with { AccessAudience = "aud-x" },
            Valid(port: 40005) with { Enabled = false },
        };
        var threads = Enumerable.Range(0, 8).Select(t => new Thread(() =>
        {
            for (var i = 0; i < 25; i++)
            {
                _store.Publish(Config(tables[(t + i) % tables.Length]));
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());

        var final = Valid(port: 40999); // never used above, so a live server with it is the end state
        _store.Publish(Config(final));

        await Until(
            () => _factory.Created.Any(s => s.IsLive && s.Options.Port == 40999),
            "the final table to be live");
        Assert.Equal(1, _factory.LiveCount);
        Assert.True(_factory.MaxLive <= 1, $"{_factory.MaxLive} servers were live at once");
        Assert.All(_factory.Created, s => Assert.True(s.StartCalls <= 1, "a server was started twice"));

        await listener.StopAsync(CancellationToken.None);
        Assert.Equal(0, _factory.LiveCount);
        Assert.All(_factory.Created, s => Assert.True(s.DisposeCalls >= 1, "a server was never disposed"));
    }

    // =====================================================================================
    // Shutdown
    // =====================================================================================

    [Fact]
    public async Task Stop_StopsAndDisposesTheServer_AndALaterReloadStartsNothing()
    {
        // Bug class: a reload racing shutdown re-binds the port after Bosun's host has stopped, or
        // shutdown leaves the server bound (the port stays held until the process dies).
        var listener = await StartedWith(Valid());
        await Until(() => _factory.LiveCount == 1, "the first server");

        await listener.StopAsync(CancellationToken.None);
        _store.Publish(Config(Valid(port: 47999)));

        Assert.Equal(0, _factory.LiveCount);
        Assert.True(_factory.Created[0].DisposeCalls >= 1);
        Assert.Single(_factory.Created);
        Assert.False(listener.IsListening);
    }

    // =====================================================================================
    // End to end through the real config store and host editor
    // =====================================================================================

    private const string HostsBody = """
        [hosts.jump]
        display_name  = "Jump"
        hostname      = "jump.example.com"
        port          = 22
        user          = "someuser"
        identity_file = "~/.ssh/id_ed25519"

          [hosts.jump.mount]
          mode = "none"

          [hosts.jump.probe]
          interval_seconds = 0
          deep_probe       = false
        """;

    private string RemoteTable(bool enabled = true, string tunnel = "bosun.example.com", int? port = null) =>
        "[remote_sessions]\n" +
        $"enabled = {(enabled ? "true" : "false")}\n" +
        $"development_area = '{_tempRoot}'\n" +
        (port is null ? "" : $"listen_port = {port}\n") +
        $"tunnel_hostname = '{tunnel}'\n" +
        "access_team_domain = 'yourteam.cloudflareaccess.com'\n" +
        "access_audience = 'aud-tag-0123'\n" +
        "allowed_email = 'you@example.com'\n" +
        "service_token_client_id = ''\n";

    [Fact]
    public async Task RealStore_HostEditSavedAndReloaded_DoesNotRestartTheListener()
    {
        // The full chain the spec describes: a host edit through the host editor rewrites hosts.toml
        // (HostConfigWriter, so listen_port = 47821 is dropped and the blank client id is kept), the
        // store reloads it and raises ConfigChanged. The table must compare equal and nothing restarts.
        var initial = RemoteTable(port: 47821) + "\n" + HostsBody.ReplaceLineEndings("\n") + "\n";
        using var harness = StoreHarness.Load(initial);
        var listener = NewListener(() => harness.Store);
        await listener.StartAsync(CancellationToken.None);
        await Until(() => _factory.LiveCount == 1, "the first server");

        var configPath = Path.Combine(_tempRoot, "hosts.toml");
        File.WriteAllText(configPath, initial);
        var writer = new HostConfigWriter(configPath, harness.Store, _ => true, new RecordingDelayTimeProvider());
        var result = await writer.SaveHostAsync(harness.Store.Current.Hosts["jump"] with { DisplayName = "Jump edited" }, HostSaveMode.Update);
        Assert.True(result.Succeeded, $"Error='{result.Error}'; [{string.Join("; ", result.ValidationErrors)}]");
        harness.Reload(File.ReadAllText(configPath));
        Assert.Equal("Jump edited", harness.Store.Current.Hosts["jump"].DisplayName);

        // The writer hands the store the same table object, so also edit a host by hand: that reload
        // parses a fresh, equal table, which must not restart the listener either.
        var handEdited = File.ReadAllText(configPath).Replace("Jump edited", "Jump hand-edited", StringComparison.Ordinal);
        harness.Reload(handEdited);
        Assert.Equal("Jump hand-edited", harness.Store.Current.Hosts["jump"].DisplayName);

        harness.Reload(RemoteTable(enabled: false) + "\n" + HostsBody.ReplaceLineEndings("\n") + "\n"); // observable marker
        await Until(() => _factory.LiveCount == 0, "the marker change");

        Assert.Single(_factory.Created);
        Assert.Equal(1, _factory.Created[0].StartCalls);
        await listener.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task RealStore_RejectedReload_LeavesTheRunningListenerAlone()
    {
        // "Reject the whole config, keep the previous one." A reload whose [remote_sessions] fails
        // validation is not a ConfigChanged. Bug class: the listener reacting to the raw file (or to
        // the reload failure) and stopping a listener whose config is still the current one.
        // Limitation: the store raises its events synchronously on the reload, so the assertion is
        // made right after it; a listener that reacted asynchronously to the failure could slip past.
        var good = RemoteTable() + "\n" + HostsBody.ReplaceLineEndings("\n") + "\n";
        using var harness = StoreHarness.Load(good);
        var listener = NewListener(() => harness.Store);
        await listener.StartAsync(CancellationToken.None);
        await Until(() => _factory.LiveCount == 1, "the first server");

        harness.Reload(RemoteTable(tunnel: "https://bosun.example.com/mcp") + "\n" + HostsBody.ReplaceLineEndings("\n") + "\n");

        Assert.Equal("bosun.example.com", harness.Store.Current.RemoteSessions.TunnelHostname);
        Assert.True(listener.IsListening);
        Assert.Equal(1, _factory.LiveCount);
        Assert.Equal(0, _factory.Created[0].StopCalls);
        Assert.Single(_factory.Created);
        await listener.StopAsync(CancellationToken.None);
    }

    // =====================================================================================
    // Fakes
    // =====================================================================================

    /// <summary>Lets a test wait for "something changed" without a clock: every fake signals it.</summary>
    private sealed class Pulse
    {
        private readonly object _lock = new();
        private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Signal()
        {
            TaskCompletionSource fired;
            lock (_lock)
            {
                fired = _next;
                _next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            fired.TrySetResult();
        }

        public async Task Until(Func<bool> condition, string what)
        {
            using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                Task next;
                lock (_lock)
                {
                    next = _next.Task;
                }

                if (condition())
                {
                    return;
                }

                try
                {
                    await next.WaitAsync(bound.Token);
                }
                catch (OperationCanceledException)
                {
                    Assert.Fail($"Timed out waiting for {what}.");
                }
            }
        }
    }

    private sealed class FakeStore : IHostConfigStore
    {
        private volatile BosunConfig _current = new() { Global = new GlobalConfig(), Hosts = new Dictionary<string, HostConfig>() };

        public BosunConfig Current => _current;

        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged;

        public event EventHandler<ConfigReloadFailedEventArgs>? ConfigReloadFailed
        {
            add { }
            remove { }
        }

        public void Set(BosunConfig config) => _current = config;

        /// <summary>What a successful reload does: replace Current, then raise ConfigChanged.</summary>
        public void Publish(BosunConfig config)
        {
            _current = config;
            ConfigChanged?.Invoke(this, new ConfigChangedEventArgs(config));
        }
    }

    private sealed class FakeServerFactory(Pulse pulse) : IRemoteMcpServerFactory
    {
        private readonly object _lock = new();
        private readonly List<FakeServer> _created = [];
        private int _live;
        private int _maxLive;

        public Func<int, Exception?> CreateFailure { get; set; } = _ => null;
        public Func<int, Exception?> StartFailure { get; set; } = _ => null;
        public Func<int, Exception?> StopFailure { get; set; } = _ => null;
        public bool YieldInLifecycle { get; set; }

        public IReadOnlyList<FakeServer> Created
        {
            get
            {
                lock (_lock)
                {
                    return _created.ToList();
                }
            }
        }

        public int LiveCount => Volatile.Read(ref _live);
        public int MaxLive => Volatile.Read(ref _maxLive);

        public IRemoteMcpServer Create(RemoteMcpServerOptions options, ToolRegistry registry)
        {
            Assert.NotNull(registry);
            int index;
            lock (_lock)
            {
                index = _created.Count;
            }

            var failure = CreateFailure(index);
            if (failure is not null)
            {
                pulse.Signal();
                throw failure;
            }

            var server = new FakeServer(this, index, options);
            lock (_lock)
            {
                _created.Add(server);
            }

            pulse.Signal();
            return server;
        }

        internal void BecameLive()
        {
            var now = Interlocked.Increment(ref _live);
            int seen;
            do
            {
                seen = Volatile.Read(ref _maxLive);
            }
            while (now > seen && Interlocked.CompareExchange(ref _maxLive, now, seen) != seen);
        }

        internal void NoLongerLive() => Interlocked.Decrement(ref _live);

        internal void Signal() => pulse.Signal();
    }

    private sealed class FakeServer(FakeServerFactory factory, int index, RemoteMcpServerOptions options) : IRemoteMcpServer
    {
        private int _startCalls;
        private int _stopCalls;
        private int _disposeCalls;
        private int _live;

        public RemoteMcpServerOptions Options { get; } = options;
        public int StartCalls => Volatile.Read(ref _startCalls);
        public int StopCalls => Volatile.Read(ref _stopCalls);
        public int DisposeCalls => Volatile.Read(ref _disposeCalls);
        public bool IsLive => Volatile.Read(ref _live) == 1;

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _startCalls);
            if (factory.YieldInLifecycle)
            {
                await Task.Yield();
            }

            var failure = factory.StartFailure(index);
            if (failure is not null)
            {
                factory.Signal();
                throw failure;
            }

            if (Volatile.Read(ref _disposeCalls) == 0 && Interlocked.Exchange(ref _live, 1) == 0)
            {
                factory.BecameLive();
            }

            factory.Signal();
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _stopCalls);
            if (factory.YieldInLifecycle)
            {
                await Task.Yield();
            }

            var failure = factory.StopFailure(index);
            if (failure is not null)
            {
                factory.Signal();
                throw failure;
            }

            Unbind();
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCalls);
            Unbind();
            return ValueTask.CompletedTask;
        }

        private void Unbind()
        {
            if (Interlocked.Exchange(ref _live, 0) == 1)
            {
                factory.NoLongerLive();
            }

            factory.Signal();
        }
    }

    private sealed record ReportedIssue(HealthLevel Severity, string Title, string Detail);

    private sealed class RecordingHealth(Pulse pulse) : IAppHealthReporter
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, ReportedIssue> _active = new(StringComparer.Ordinal);

        public bool IsActive(string code)
        {
            lock (_lock)
            {
                return _active.ContainsKey(code);
            }
        }

        public ReportedIssue? Get(string code)
        {
            lock (_lock)
            {
                return _active.GetValueOrDefault(code);
            }
        }

        public void ReportIssue(string code, HealthLevel severity, string title, string detail)
        {
            lock (_lock)
            {
                _active[code] = new ReportedIssue(severity, title, detail);
            }

            pulse.Signal();
        }

        public void ClearIssue(string code)
        {
            lock (_lock)
            {
                _active.Remove(code);
            }

            pulse.Signal();
        }

        public void ObserveRclone(Bosun.Rclone.Process.RcloneProcessStatus status, Bosun.Rclone.Process.RcloneProcessFaultKind faultKind, string? message) { }
        public void ObserveStartup(Bosun.Hosting.StartupReadiness readiness) { }
        public void ObserveSupervisorLoop(bool started, bool isRunning) { }
        public void BeginShutdown() { }
    }

    /// <summary>The real <see cref="HostConfigStore"/>, driven by fakes: no file, no watcher, no
    /// clock. A reload is synchronous on <see cref="Reload"/>.</summary>
    private sealed class StoreHarness : IDisposable
    {
        private StoreHarness(HostConfigStore store, FakeConfigFileReader reader, FakeConfigFileWatcher watcher, FakeTimeProvider time, HostConfigStoreOptions options)
        {
            Store = store;
            _reader = reader;
            _watcher = watcher;
            _time = time;
            _options = options;
        }

        private readonly FakeConfigFileReader _reader;
        private readonly FakeConfigFileWatcher _watcher;
        private readonly FakeTimeProvider _time;
        private readonly HostConfigStoreOptions _options;

        public HostConfigStore Store { get; }

        public static StoreHarness Load(string text)
        {
            var reader = new FakeConfigFileReader { Content = text };
            var watcher = new FakeConfigFileWatcher();
            var time = new FakeTimeProvider();
            var options = new HostConfigStoreOptions();
            var store = HostConfigStore.Load("hosts.toml", reader, watcher, time, _ => true, options);
            return new StoreHarness(store, reader, watcher, time, options);
        }

        public void Reload(string text)
        {
            _reader.Content = text;
            _watcher.RaiseChanged();
            _time.Advance(_options.DebounceDelay);
        }

        public void Dispose() => Store.Dispose();
    }
}
