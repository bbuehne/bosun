using System.Reflection;
using Bosun.Configuration;
using Bosun.Health;
using Bosun.Hosting;
using Bosun.Probe;
using Bosun.Rclone;
using Bosun.Rclone.Process;
using Bosun.Supervisor;
using Bosun.SystemEventIntegration;
using Bosun.Terminal;
using Bosun.Tests.Supervisor.Fakes;
using Bosun.Tests.Supervisor.Independent.Fakes;
using Bosun.Tests.SystemEventIntegration.Fakes;
using Bosun.Tests.Terminal.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using FakeTimeProvider = Bosun.Tests.Configuration.Fakes.FakeTimeProvider;

namespace Bosun.Tests.Hosting.Independent.StartupWindow;

/// <summary>
/// Independent test-author harness for bs-k4yc: the real <see cref="StartupOrchestrator"/>,
/// <see cref="MountSupervisor"/>, <see cref="SystemEventSupervisorAdapter"/> and
/// <see cref="RcloneProcessService"/>, over fakes, with the supervisor's start held open wherever a test
/// wants it. Written from docs/ARCHITECTURE.md sections 3 and 4 and ADR-012 (amendment of 2026-12-21),
/// ADR-017 and ADR-023.
/// </summary>
/// <remarks>
/// <para>No sleeps and no wall clock: every timer in the system runs on a <see cref="FakeTimeProvider"/>,
/// and tests wait on signals. <see cref="Guard"/> only turns a hang into a failure.</para>
/// <para>While the start is held the supervisor does nothing else, so events raised then have one order.
/// A suspend is raised as Windows raises it: on another thread, which the adapter blocks until the drain
/// confirms or the suspend budget has passed. Here the budget passes, because a held start cannot drain.</para>
/// <para><see cref="AssertSafety"/> checks the rules no sequence of events may break.
/// <see cref="AssertMatchesLatestInputs"/> compares the end state with a model that knows only the latest
/// config, the latest rclone status and whether the last power event was a suspend.</para>
/// </remarks>
internal sealed class StartupWorld : IAsyncDisposable
{
    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(5);

    private readonly string root;
    private readonly ServiceProvider services;
    private readonly List<RcloneProcessStatus> statuses = [];
    private readonly List<(int Seen, RcloneProcessStatus Status, TaskCompletionSource Tcs)> statusWaiters = [];
    private readonly List<IReadOnlyList<WorldMount>> upAtSuspend = [];
    private readonly HashSet<string> oncePersistent = new(StringComparer.Ordinal);
    private Task? start;

    public StartupWorld(params HostSpec[] hosts)
    {
        Hosts = hosts;
        RememberTiers(hosts);
        Rclone = new WorldRclone(Tape, Checkpoints);
        Probe = new WorldProbe(Tape, Checkpoints, Rclone);
        ConfigStore = new ReloadableConfigStoreDouble(HostSpec.Parse(hosts));

        root = Path.Combine(Path.GetTempPath(), "bosun-tests", "startup-window-independent", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "hosts.toml");
        File.WriteAllText(configPath, "[global]\n");

        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddSingleton<IHostConfigStore>(ConfigStore);
        collection.AddSingleton<IRcloneClient>(Rclone);
        collection.AddSingleton<IRcloneProcessLauncher>(Rclone);
        collection.AddSingleton<IRcloneRemoteProvisioner>(Rclone);
        collection.AddSingleton<IProbe>(Probe);
        collection.AddSingleton(sp => new RcloneProcessService(
            Rclone,
            Rclone,
            new RcloneProcessServiceOptions
            {
                RcloneRcPort = 5572,
                RcloneConfigPath = Path.Combine(root, "rclone.conf"),
                RestartDelay = RestartDelay,

                // The liveness check is not under test and would keep a timer on RcloneTime for ever.
                LivenessCheckInterval = TimeSpan.Zero,
            },
            RcloneTime,
            sp.GetRequiredService<ILogger<RcloneProcessService>>(),
            new RcloneRcCredential("bosun-test-user", "bosun-test-pass")));
        collection.AddSingleton(sp => new MountSupervisor(
            ConfigStore,
            Rclone,
            Probe,
            new FakeDriveTypeReader(),
            SupervisorTime,
            sp.GetRequiredService<ILogger<MountSupervisor>>()));
        collection.AddSingleton<IMountSupervisor>(sp => sp.GetRequiredService<MountSupervisor>());
        collection.AddSingleton<IFirstRunConfigBootstrapper, FirstRunConfigBootstrapper>();
        collection.AddSingleton<IWinFspDetector>(new WinFspDetector(() => @"C:\WinFsp"));

        // In memory only; the real Terminal fragment path is never named.
        collection.AddSingleton<IFragmentFileSystem>(new FakeFragmentFileSystem());
        collection.AddSingleton(new FragmentWriterOptions { FragmentPath = Path.Combine(root, "fake-fragments", "bosun.json") });
        collection.AddSingleton<IFragmentWriter, FragmentWriter>();
        collection.AddSingleton(sp => new FragmentRewriteCoordinator(
            sp.GetRequiredService<IFragmentWriter>(),
            ConfigStore,
            sp.GetRequiredService<ILogger<FragmentRewriteCoordinator>>()));

        collection.AddSingleton<ISystemEventSource>(Events);
        collection.AddSingleton<TimeProvider>(AdapterTime);
        collection.AddSingleton(new AppHealthService(new FakeTimeProvider()));
        collection.AddSingleton<IAppHealth>(sp => sp.GetRequiredService<AppHealthService>());
        collection.AddSingleton<IAppHealthReporter>(sp => sp.GetRequiredService<AppHealthService>());

        services = collection.BuildServiceProvider();
        Orchestrator = new StartupOrchestrator(
            services,
            new BosunHostOptions { LogDirectory = root, ConfigPath = configPath },
            services.GetRequiredService<IFirstRunConfigBootstrapper>(),
            services.GetRequiredService<IWinFspDetector>(),
            services.GetRequiredService<ILogger<StartupOrchestrator>>());
    }

    public Tape Tape { get; } = new();

    public Checkpoints Checkpoints { get; } = new();

    public WorldRclone Rclone { get; }

    public WorldProbe Probe { get; }

    public FakeSystemEventSource Events { get; } = new();

    public FakeTimeProvider RcloneTime { get; } = new();

    public FakeTimeProvider SupervisorTime { get; } = new();

    public FakeTimeProvider AdapterTime { get; } = new();

    public ReloadableConfigStoreDouble ConfigStore { get; }

    public StartupOrchestrator Orchestrator { get; }

    public MountSupervisor Supervisor => services.GetRequiredService<MountSupervisor>();

    public RcloneProcessService RcloneService => services.GetRequiredService<RcloneProcessService>();

    public IAppHealth Health => services.GetRequiredService<IAppHealth>();

    /// <summary>The latest config, as the test published it.</summary>
    public IReadOnlyList<HostSpec> Hosts { get; private set; }

    /// <summary>Whether the last power event raised was a suspend.</summary>
    public bool Asleep { get; private set; }

    public Task Start => start ?? throw new InvalidOperationException("the start has not been called");

    // ------------------------------------------------------------------------------------------
    // Driving it
    // ------------------------------------------------------------------------------------------

    /// <summary>Starts Bosun and returns once the start is held at <paramref name="point"/>.</summary>
    public async Task<Hold> StartHeldAtAsync(string point, CancellationToken cancellationToken = default)
    {
        var hold = Checkpoints.Arm(point);
        BeginStart(cancellationToken);
        await ReachAsync(hold);
        return hold;
    }

    public void BeginStart(CancellationToken cancellationToken = default)
    {
        start = Orchestrator.StartAsync(cancellationToken);

        // After the orchestrator's own handler, so a status seen here has been counted there.
        RcloneService.StatusChanged += OnStatusChanged;
    }

    /// <summary>Waits until the start is at <paramref name="hold"/>.</summary>
    public async Task ReachAsync(Hold hold)
    {
        try
        {
            await Task.WhenAny(hold.Entered, Start).WaitAsync(Guard);
        }
        catch (TimeoutException ex)
        {
            throw new InvalidOperationException(
                Explain($"the start never got to {hold.Point}; held at [{string.Join("; ", Checkpoints.Holding())}]"), ex);
        }

        Assert.True(hold.Entered.IsCompleted, Explain($"the start finished without reaching {hold.Point}"));
    }

    /// <summary>Starts Bosun and returns once the first provisioning call of each of <paramref name="hostKeys"/>
    /// is held. The start does not wait for them: a host whose own remote is confirmed may mount meanwhile
    /// (bs-dh6n), so hold every host to have none of them mount.</summary>
    public async Task<IReadOnlyList<Hold>> StartWithProvisioningHeldAsync(params string[] hostKeys)
    {
        var holds = hostKeys.Select(k => Checkpoints.Arm($"provision:{k}")).ToList();
        BeginStart();
        await Task.WhenAll(holds.Select(h => h.Entered)).WaitAsync(Guard);
        return holds;
    }

    /// <summary>Releases the start, and waits for it and for everything queued behind it.</summary>
    public async Task FinishStartAsync(params IEnumerable<Hold> holds)
    {
        foreach (var hold in holds)
        {
            hold.Release();
        }

        await Start.WaitAsync(Guard);
        await QuiesceAsync();
    }

    /// <summary>Windows announces a sleep, waits for Bosun as long as the budget allows, and goes on.</summary>
    public async Task SuspendAsync()
    {
        AssertEventsCanArrive();
        Asleep = true;
        upAtSuspend.Add(Rclone.RecordSuspend());

        var handler = Task.Run(Events.RaiseSuspend);

        // The adapter arms its budget timer right after it has told the supervisor.
        await AdapterTime.WhenActiveTimerCountAtLeastAsync(1).WaitAsync(Guard);
        Tape.Record(Happened.SuspendSeen);
        AdapterTime.Advance(TimeSpan.FromSeconds(GlobalConfig.DefaultSuspendUnmountTimeoutSeconds));
        await handler.WaitAsync(Guard);
    }

    public void Resume()
    {
        AssertEventsCanArrive();
        Asleep = false;
        Tape.Record(Happened.Resume);
        Events.RaiseResume();
    }

    public void Publish(params HostSpec[] hosts)
    {
        Hosts = hosts;
        RememberTiers(hosts);
        Tape.Record(Happened.ConfigPublished);
        ConfigStore.Publish(HostSpec.Parse(hosts));
    }

    /// <summary>"Restart rclone", which reports Starting and then Healthy or Faulted.</summary>
    public async Task RestartRcloneAsync(RcdLaunch outcome = RcdLaunch.Succeed)
    {
        Rclone.Launches = outcome;
        Assert.Equal(outcome == RcdLaunch.Succeed, await RcloneService.RestartAsync().WaitAsync(Guard));
        Rclone.Launches = RcdLaunch.Succeed;
    }

    public async Task CrashRcloneAsync()
    {
        var seen = StatusesSeen;
        Rclone.Crash();
        await StatusAsync(seen, RcloneProcessStatus.Faulted);
    }

    /// <summary>rclone's own retry, five seconds after a fault.</summary>
    public async Task RetryRcloneAsync(RcdLaunch outcome = RcdLaunch.Succeed)
    {
        Rclone.Launches = outcome;
        await RcloneTime.WhenActiveTimerCountAtLeastAsync(1).WaitAsync(Guard);
        var seen = StatusesSeen;
        RcloneTime.Advance(RestartDelay);
        await StatusAsync(seen, outcome == RcdLaunch.Succeed ? RcloneProcessStatus.Healthy : RcloneProcessStatus.Faulted);
        Rclone.Launches = RcdLaunch.Succeed;
    }

    /// <summary>Everything raised so far has been acted on. The supervisor's queue is first in, first out, but
    /// an action can queue another behind the marker, so markers go in until nothing changes any more.</summary>
    public async Task QuiesceAsync()
    {
        var unchanged = 0;
        var last = (-1, -1);
        while (unchanged < 3)
        {
            await Orchestrator.WhenRcloneReconciledAsync().WaitAsync(Guard);
            var marker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Supervisor.Enqueue(_ =>
            {
                marker.TrySetResult();
                return Task.CompletedTask;
            });

            // A loop that has ended (a shutdown, or a start that was cancelled) runs no marker and changes
            // nothing any more: what is left to wait for is the rest of the work already in flight.
            await Task.WhenAny(marker.Task, Supervisor.LoopExited).WaitAsync(Guard);

            var now = (Tape.Count, Supervisor.GetTransitionHistory().Count);
            unchanged = now == last ? unchanged + 1 : 0;
            last = now;
        }
    }

    /// <summary>Twelve minutes of supervisor time: longer than every retry ladder's longest step (300 s) twice.</summary>
    public async Task SettleAsync()
    {
        await QuiesceAsync();
        for (var elapsed = TimeSpan.Zero; elapsed < TimeSpan.FromMinutes(12); elapsed += TimeSpan.FromSeconds(30))
        {
            SupervisorTime.Advance(TimeSpan.FromSeconds(30));
            await QuiesceAsync();
        }
    }

    // ------------------------------------------------------------------------------------------
    // Looking at it
    // ------------------------------------------------------------------------------------------

    public MountState State(string hostKey) => Snapshot(hostKey).State;

    public HostMountSnapshot Snapshot(string hostKey) => Supervisor.GetSnapshot().Single(s => s.HostKey == hostKey);

    public int Provisions(string hostKey) => Tape.Of(Happened.Provision, hostKey).Count;

    public IReadOnlyList<string> DrivesUp() => Rclone.Mounts.Select(m => m.Drive).ToList();

    public IReadOnlyList<string> RcloneIssues() =>
        Health.Current.Issues.Select(i => i.Code).Where(c => c.StartsWith("rclone.", StringComparison.Ordinal)).ToList();

    /// <summary>
    /// What no order of events may break:
    /// <list type="number">
    /// <item>I8: no mount/mount between a suspend and the resume after it.</item>
    /// <item>I1 and ADR-017: every mount/mount follows a passed shallow probe and then a passed deep probe of
    /// that host, both sent after the host's previous mount and after the last wake.</item>
    /// <item>I8, and the accepted limit bs-v3ka: a drive that was up when a suspend arrived is unmounted, and
    /// nothing else is done to its host first (unless rcd died and took the mount with it).</item>
    /// <item>No mount/mount at a letter that still holds a mount.</item>
    /// </list>
    /// </summary>
    public void AssertSafety()
    {
        var entries = Tape.Entries;
        Assert.True(Rclone.Violations.Count == 0, Explain(string.Join("; ", Rclone.Violations)));

        var asleep = false;
        var toldOfIt = false;
        var lastWake = -1;
        var suspends = 0;
        foreach (var entry in entries)
        {
            switch (entry.What)
            {
                case Happened.Suspend:
                    asleep = true;
                    toldOfIt = false;
                    foreach (var mount in upAtSuspend[suspends++])
                    {
                        AssertUnmountedNext(entries, entry.Index, mount);
                    }

                    break;
                case Happened.SuspendSeen:
                    toldOfIt = true;
                    break;
                case Happened.Resume:
                    // A resume with no suspend before it is not a wake: nothing was taken down for it.
                    lastWake = asleep ? entry.Index : lastWake;
                    asleep = false;
                    break;
                case Happened.MountSent:
                    Assert.False(asleep && toldOfIt, Explain($"mount/mount while suspended (I8): {entry}"));
                    if (asleep && entry.Ok)
                    {
                        // Sent before the suspend reached Bosun: allowed, but the drive may not outlive it.
                        AssertUnmountedNext(entries, entry.Index, new WorldMount(entry.Host!, entry.Drive!, "", ""));
                    }

                    AssertFreshlyProbed(entries, entry, lastWake);
                    break;
            }
        }
    }

    /// <summary>
    /// The model. It knows the latest config, whether rclone is up and whether the machine is asleep, and
    /// nothing about how they were reached.
    /// </summary>
    public void AssertMatchesLatestInputs()
    {
        AssertSafety();

        var healthy = Rclone.Alive;
        var snapshots = Supervisor.GetSnapshot().ToDictionary(s => s.HostKey, StringComparer.Ordinal);

        // A removed host is forgotten only once its drive is confirmed gone (rule 4), and a dead rcd can
        // confirm nothing. So until rclone is back it may still be there, and only as Draining.
        var leaving = snapshots.Values
            .Where(s => !healthy && s.State == MountState.Draining && Hosts.All(h => h.Key != s.HostKey))
            .Select(s => s.HostKey);
        AssertSame("supervised hosts", Hosts.Select(h => h.Key).Concat(leaving), snapshots.Keys);

        var up = Rclone.Mounts.Select(m => m.Host).ToHashSet(StringComparer.Ordinal);
        AssertSame(
            "mounts",
            Hosts.Where(h => healthy && !Asleep && Probe.Answers(h.Hostname)
                    && (h.Mode == MountMode.Persistent || (MayBeUp(h) && up.Contains(h.Key))))
                .Select(h => $"{h.Drive} {h.Fs} on {h.Hostname}"),
            Rclone.Mounts.Select(m => $"{m.Drive} {m.Fs} on {m.Hostname}"));

        foreach (var host in Hosts)
        {
            var snapshot = snapshots[host.Key];
            if (Asleep)
            {
                // Draining is allowed only against a dead rcd, which cannot confirm the drive is gone.
                Assert.True(
                    snapshot.State is not (MountState.Mounted or MountState.Mounting) && !(healthy && snapshot.State == MountState.Draining),
                    Explain($"{host.Key} is {snapshot.State} while suspended"));
            }
            else if (healthy)
            {
                var wanted = host.Mode == MountMode.None ? MountState.Disabled
                    : !Probe.Answers(host.Hostname) ? MountState.Unreachable
                    : host.Mode == MountMode.Persistent || up.Contains(host.Key) ? MountState.Mounted
                    : MountState.Ready;
                Assert.True(snapshot.State == wanted, Explain($"{host.Key} is {snapshot.State}, expected {wanted}"));
            }

            AssertGate(host.Key, healthy);
            if (healthy)
            {
                Assert.True(
                    Rclone.RemoteHostname(host.Key) == host.Hostname,
                    Explain($"the remote of {host.Key} points at {Rclone.RemoteHostname(host.Key) ?? "nothing"}, expected {host.Hostname}"));
            }
        }

        AssertUserIsTold(healthy);
    }

    /// <summary>The mounting gate as the supervisor holds it, with the latest fault as its reason.</summary>
    public void AssertGate(string hostKey, bool open)
    {
        var snapshot = Snapshot(hostKey);
        Assert.True(
            snapshot.MountUnavailableCause == (open ? null : MountingUnavailableCause.RcloneUnhealthy),
            Explain($"the gate is {snapshot.MountUnavailableCause?.ToString() ?? "open"}, expected {(open ? "open" : "closed")}"));
        Assert.Equal(open ? null : RcloneService.LastFaultMessage, snapshot.MountUnavailableReason);
    }

    /// <summary>Readiness and the banner. Neither waits for the supervisor's start (ADR-012 amendment, 1).</summary>
    public void AssertUserIsTold(bool healthy)
    {
        var readiness = Orchestrator.Current;
        Assert.True(readiness.RcloneHealthy == healthy, Explain($"readiness says rclone healthy = {readiness.RcloneHealthy}"));
        Assert.Equal(healthy ? null : RcloneService.LastFaultMessage, readiness.RcloneFaultMessage);
        if (healthy)
        {
            Assert.Empty(readiness.ProvisioningFailuresByHost);
        }

        AssertSame("banner", healthy ? [] : [IssueFor(RcloneService.FaultKind)], RcloneIssues());
    }

    /// <summary>The production types still subscribed to <paramref name="eventName"/> of <paramref name="source"/>.</summary>
    public static IReadOnlyList<string> ProductionSubscribers(object source, string eventName)
    {
        var field = source.GetType().GetField(eventName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{source.GetType().Name} has no field-like event {eventName}");
        return ((Delegate?)field.GetValue(source))?.GetInvocationList()
            .Select(d => d.Method.DeclaringType?.FullName ?? "?")
            .Where(name => !name.StartsWith("Bosun.Tests.", StringComparison.Ordinal))
            .ToList() ?? [];
    }

    public string Explain(string problem) => string.Join(
        Environment.NewLine,
        [
            problem,
            "--- tape ---",
            Tape.Dump(),
            "--- hosts ---",
            .. Supervisor.GetSnapshot().Select(s => $"{s.HostKey} {s.State} {s.Drive} ({s.LastTransitionTrigger})"),
        ]);

    public Task StopAsync(CancellationToken cancellationToken = default) =>
        Orchestrator.StopAsync(cancellationToken).WaitAsync(Guard);

    public async ValueTask DisposeAsync()
    {
        // A start left held would keep the supervisor's queue busy and the stop would wait behind it.
        Checkpoints.ReleaseAll();
        if (start is not null)
        {
            await StopAsync();
        }

        await Orchestrator.DisposeAsync();
        await services.DisposeAsync();
        Directory.Delete(root, recursive: true);
    }

    // ------------------------------------------------------------------------------------------

    private void RememberTiers(IEnumerable<HostSpec> hosts) =>
        oncePersistent.UnionWith(hosts.Where(h => h.Mode == MountMode.Persistent).Select(h => h.Key));

    /// <summary>An on-demand host is down unless the user mounted it, which no test here does, with one
    /// exception: an edit from persistent to on-demand keeps the live mount (ARCHITECTURE section 4,
    /// rule 7), so such a host may be up, and if it is it must be right.</summary>
    private bool MayBeUp(HostSpec host) => host.Mode == MountMode.OnDemand && oncePersistent.Contains(host.Key);

    private void AssertUnmountedNext(IReadOnlyList<TapeEntry> entries, int suspend, WorldMount mount)
    {
        var next = entries.Skip(suspend + 1).FirstOrDefault(e => e.What switch
        {
            Happened.RcdExited => true,
            Happened.Unmount or Happened.MountSent => string.Equals(e.Drive, mount.Drive, StringComparison.OrdinalIgnoreCase),
            Happened.ShallowProbe or Happened.DeepProbe or Happened.MountedProbe => e.Host == mount.Host && e.StartedAt > suspend,
            _ => false,
        });
        Assert.True(
            next?.What is Happened.Unmount or Happened.RcdExited,
            Explain($"{mount.Drive} was up at the suspend ({suspend}); its unmount had to come next, got: {next?.ToString() ?? "nothing"}"));
    }

    private void AssertFreshlyProbed(IReadOnlyList<TapeEntry> entries, TapeEntry mount, int lastWake)
    {
        var ofHost = entries.Take(mount.Index).Where(e => e.Host == mount.Host).ToList();
        var since = Math.Max(lastWake, ofHost.LastOrDefault(e => e.What == Happened.MountSent)?.Index ?? -1);
        var shallow = ofHost.LastOrDefault(e => e.What == Happened.ShallowProbe);
        var deep = ofHost.LastOrDefault(e => e.What == Happened.DeepProbe);
        Assert.True(
            shallow is { Ok: true } && shallow.StartedAt > since,
            Explain($"no shallow probe passed since {since} (I1): {mount}"));
        Assert.True(
            deep is { Ok: true } && deep.StartedAt > since && deep.Index > shallow.Index,
            Explain($"no deep probe passed since {since} (I1): {mount}"));
    }

    private void AssertSame(string what, IEnumerable<string> expected, IEnumerable<string> actual)
    {
        var wanted = expected.Order(StringComparer.Ordinal).ToList();
        var got = actual.Order(StringComparer.Ordinal).ToList();
        Assert.True(
            wanted.SequenceEqual(got),
            Explain($"{what}: expected [{string.Join("; ", wanted)}], got [{string.Join("; ", got)}]"));
    }

    private int StatusesSeen
    {
        get
        {
            lock (statuses)
            {
                return statuses.Count;
            }
        }
    }

    private void OnStatusChanged(object? sender, RcloneProcessStatusChangedEventArgs e)
    {
        lock (statuses)
        {
            statuses.Add(e.Status);
            foreach (var waiter in statusWaiters.Where(w => w.Seen < statuses.Count && w.Status == e.Status).ToList())
            {
                statusWaiters.Remove(waiter);
                waiter.Tcs.TrySetResult();
            }
        }
    }

    private Task StatusAsync(int seen, RcloneProcessStatus status)
    {
        lock (statuses)
        {
            if (statuses.Skip(seen).Contains(status))
            {
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            statusWaiters.Add((seen, status, tcs));
            return tcs.Task.WaitAsync(Guard);
        }
    }

    /// <summary>The fake source raises whether or not it was started; the real one cannot.</summary>
    private void AssertEventsCanArrive()
    {
        Assert.Equal(1, Events.StartCalls);
        Assert.True(Events.HasSubscribers, "nothing is subscribed to the system events");
    }

    /// <summary>The published issue codes, as literals.</summary>
    private static string IssueFor(RcloneProcessFaultKind kind) => kind switch
    {
        RcloneProcessFaultKind.LaunchFailed => "rclone.launch-failed",
        RcloneProcessFaultKind.ExecutableNotFound => "rclone.executable-not-found",
        RcloneProcessFaultKind.ProcessExitedUnexpectedly => "rclone.exited-unexpectedly",
        _ => throw new InvalidOperationException($"no test here produces {kind}"),
    };
}
