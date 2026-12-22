using System.Diagnostics;
using Bosun.Configuration;
using Bosun.Health;
using Bosun.Hosting;
using Bosun.Probe;
using Bosun.Rclone;
using Bosun.Rclone.Process;
using Bosun.Supervisor;
using Bosun.SystemEventIntegration;
using Bosun.Terminal;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.Supervisor.Fakes;
using Bosun.Tests.Supervisor.Independent.Fakes;
using Bosun.Tests.SystemEventIntegration.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bosun.Tests.Hosting.Independent.RemoteProvisioning;

/// <summary>
/// The whole of Bosun below the window, over <see cref="RcdDouble"/>: the real startup sequence, supervisor,
/// provisioning, remote provisioner, fragment coordinator, rclone process service and system-event adapter, on
/// ONE injected clock, so a request's timeout, a retry ladder and a probe interval keep their real proportions.
/// Written from docs/ARCHITECTURE.md sections 3, 4 and 6 and ADR-012's amendment of bs-dh6n.
/// </summary>
internal sealed class RemoteWorld : IAsyncDisposable
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);
    private static readonly string[] OnTheChannel = ["shallow:", "deep:", "mount:", "connect:mount:", "answer:mount:", "unmount:"];

    private readonly string root;
    private readonly ServiceProvider services;
    private Task? start;

    public RemoteWorld(params Machine[] machines)
    {
        Machines = machines;
        Rcd = new RcdDouble(Clock, Gates) { Judge = Judge };
        Probe = new MachineProbe(Clock, Gates, Rcd);
        Store = new ReloadableConfigStoreDouble(Machine.Config(machines));

        root = Path.Combine(Path.GetTempPath(), "bosun-tests", "remote-provisioning-independent", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "hosts.toml");
        File.WriteAllText(configPath, "[global]\n");

        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddSingleton<TimeProvider>(Clock);
        collection.AddSingleton<IHostConfigStore>(Store);
        collection.AddSingleton<IRcloneClient>(Rcd);
        collection.AddSingleton<IRcloneProcessLauncher>(Rcd);
        collection.AddSingleton<IKnownHostsFileLocator, KnownHosts>();
        collection.AddSingleton<IRcloneRemoteProvisioner, RcloneRemoteProvisioner>();
        collection.AddSingleton<IProbe>(Probe);
        collection.AddSingleton(sp => new RcloneProcessService(
            Rcd,
            Rcd,
            new RcloneProcessServiceOptions
            {
                RcloneRcPort = 5572,
                RcloneConfigPath = Path.Combine(root, "rclone.conf"),
                LivenessCheckInterval = TimeSpan.Zero,
            },
            Clock,
            sp.GetRequiredService<ILogger<RcloneProcessService>>(),
            new RcloneRcCredential("bosun-test-user", "bosun-test-pass")));
        collection.AddSingleton(sp => new MountSupervisor(
            Store, Rcd, Probe, new FakeDriveTypeReader(), Clock, sp.GetRequiredService<ILogger<MountSupervisor>>()));
        collection.AddSingleton<IMountSupervisor>(sp => sp.GetRequiredService<MountSupervisor>());
        collection.AddSingleton<IFirstRunConfigBootstrapper, FirstRunConfigBootstrapper>();
        collection.AddSingleton<IWinFspDetector>(new WinFspDetector(() => @"C:\WinFsp"));
        collection.AddSingleton<IFragmentWriter>(Fragment);
        collection.AddSingleton(sp => new FragmentRewriteCoordinator(
            Fragment, Store, sp.GetRequiredService<ILogger<FragmentRewriteCoordinator>>(), Clock));
        collection.AddSingleton<ISystemEventSource>(Events);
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

    public FakeTimeProvider Clock { get; } = new();

    public Gates Gates { get; } = new();

    public RcdDouble Rcd { get; }

    public MachineProbe Probe { get; }

    public FragmentDouble Fragment { get; } = new();

    public ReloadableConfigStoreDouble Store { get; }

    public FakeSystemEventSource Events { get; } = new();

    public StartupOrchestrator Orchestrator { get; }

    public MountSupervisor Supervisor => services.GetRequiredService<MountSupervisor>();

    /// <summary>The newest config, as the test published it.</summary>
    public IReadOnlyList<Machine> Machines { get; private set; }

    public bool Asleep { get; private set; }

    public bool Started => start is { IsCompleted: true };

    // ---- driving it -----------------------------------------------------------------------

    public async Task<RemoteWorld> StartedAsync()
    {
        BeginStart();
        await UntilAsync(() => Started, "the start finishes");
        await QuietAsync();
        return this;
    }

    public void BeginStart() => start = Task.Run(() => Orchestrator.StartAsync(CancellationToken.None));

    public void Publish(params Machine[] machines)
    {
        Machines = machines;
        Rcd.Say($"config: {string.Join(", ", machines.Select(m => $"{m.Key} {m.Mode} {m.Drive} {RcdDouble.Show(m.At)}"))}");
        Store.Publish(Machine.Config(machines));
    }

    /// <summary>Publishes the newest config with one host changed.</summary>
    public void Edit(string key, Func<Machine, Machine> change) =>
        Publish([.. Machines.Select(m => m.Key == key ? change(m) : m)]);

    public Task<bool> RestartRcloneAsync()
    {
        Rcd.Say("user restarts rclone");
        return services.GetRequiredService<RcloneProcessService>().RestartAsync().WaitAsync(Guard);
    }

    public async Task CrashRcloneAsync()
    {
        Rcd.Crash();
        await QuietAsync();
    }

    /// <summary>Windows announces a sleep and waits for Bosun, as long as the budget allows.</summary>
    public async Task SuspendAsync()
    {
        Rcd.Say("suspend");
        Asleep = true;
        var handler = Task.Run(Events.RaiseSuspend);
        await UntilAsync(() => handler.IsCompleted || ChannelIsHeld, "the suspend is handled, or waits behind a held call");
        if (!handler.IsCompleted)
        {
            await QuietAsync();
            var budget = TimeSpan.FromSeconds(GlobalConfig.DefaultSuspendUnmountTimeoutSeconds);
            while (!handler.IsCompleted)
            {
                await Task.WhenAny(handler, Clock.WhenTimerDueWithinAsync(Clock.GetUtcNow(), Clock.GetUtcNow() + budget)).WaitAsync(Guard);
                await AdvanceAsync(budget);
            }
        }

        await handler.WaitAsync(Guard);
        await QuietAsync();
    }

    public async Task ResumeAsync()
    {
        Rcd.Say("resume");
        Asleep = false;
        Events.RaiseResume();
        await QuietAsync();
    }

    /// <summary>Moves the clock, and lets everything that falls due run, a step at a time.</summary>
    public async Task AdvanceAsync(TimeSpan total, TimeSpan? step = null)
    {
        // A call the test has just released lands now: its continuation runs on the thread pool, and on a busy machine
        // the clock could otherwise pass it and make the call land later than the test says (bs-ppn3).
        await QuietAsync();
        var by = step ?? TimeSpan.FromSeconds(1);
        for (var done = TimeSpan.Zero; done < total; done += by)
        {
            if (ReleaseWhatRcdCannotHoldAnyLonger(by))
            {
                // What was let go lands now, not in a race with the time that is about to pass.
                await QuietAsync();
            }

            Clock.Advance(by);
            await QuietAsync();
        }
    }

    /// <summary>The accepted limit (ADR-012's amendment, decision 1): what rcd holds for more than 30 s after its
    /// caller gave up is out of scope, so no test here holds a request that long.</summary>
    private bool ReleaseWhatRcdCannotHoldAnyLonger(TimeSpan step)
    {
        var any = false;
        foreach (var gate in Gates.Held.Where(g => g.CallerGaveUpAt is { } since && Clock.GetUtcNow() + step - since >= TimeSpan.FromSeconds(30)))
        {
            Rcd.Say($"release {gate.Point}: nearly 30 s since its caller gave up");
            gate.Release();
            any = true;
        }

        return any;
    }

    /// <summary>Lets everything go that is held or armed, one at a time and in a fixed order, so that a seed is the
    /// same sequence every time.</summary>
    public async Task ReleaseAllAsync()
    {
        Gates.Disarm();
        while (Gates.Held is { Count: > 0 } held)
        {
            held[0].Release();
            await QuietAsync();
        }
    }

    public async Task UntilAsync(Func<bool> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Require(!Rcd.Runaway, () => Explain($"more than {RcdDouble.CallLimit} calls: something repeats without a wait"));
            Require(watch.Elapsed < Guard, () => Explain($"never happened: {what}"));
            await Task.Run(static () => { });
        }
    }

    /// <summary>
    /// Everything raised so far has been acted on, except what waits for a held call or for the clock: the
    /// supervisor's channel has been through (unless it is itself held) and nothing changed in several rounds.
    /// </summary>
    public async Task QuietAsync()
    {
        var watch = Stopwatch.StartNew();
        var last = default((int, int, int, int, bool, bool));
        for (var unchanged = 0; unchanged < 6;)
        {
            Require(!Rcd.Runaway, () => Explain($"more than {RcdDouble.CallLimit} calls: something repeats without a wait"));
            Require(watch.Elapsed < Guard, () => Explain($"the world never became quiet (started: {Started}, rclone reconciled: {Orchestrator.WhenRcloneReconciledAsync().IsCompleted})"));
            await Task.Run(static () => { });
            if (Started && !ChannelIsHeld)
            {
                var through = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Supervisor.Enqueue(_ =>
                {
                    through.TrySetResult();
                    return Task.CompletedTask;
                });
                await UntilAsync(() => through.Task.IsCompleted || ChannelIsHeld, "the supervisor's channel moves");
            }

            var now = (Rcd.Total, Transitions, Gates.Held.Count, Fragment.Started, Orchestrator.WhenRcloneReconciledAsync().IsCompleted, Started);

            // Rclone being reconciled, or the start under way, while no call is held is code at work, however long
            // that takes (a first call is compiled first).
            var working = Rcd.IsBusy || (now.Item3 == 0 && !(now.Item5 && now.Item6));
            unchanged = now == last && !working ? unchanged + 1 : 0;
            last = now;
        }
    }

    /// <summary>Everything the script broke is mended, and the clock runs for longer than any ladder's longest
    /// step twice. Nothing is asked of the user.</summary>
    public async Task MendEverythingAsync()
    {
        Rcd.Say("everything mended");
        Rcd.LaunchFails = false;
        Rcd.AcceptAll();
        Probe.LightAll();
        Fragment.Mend();
        await ReleaseAllAsync();
        await QuietAsync();
        if (Asleep)
        {
            await ResumeAsync();
        }

        await AdvanceAsync(TimeSpan.FromMinutes(12), TimeSpan.FromSeconds(5));
    }

    // ---- looking at it --------------------------------------------------------------------

    public Machine Host(string key) => Machines.Single(m => m.Key == key);

    public HostMountSnapshot Snapshot(string key) => Supervisor.GetSnapshot().Single(s => s.HostKey == key);

    public bool IsMountedRight(string key) =>
        Rcd.Up.Any(m => m.Key == key && m.Shows == Host(key).At && m.Drive == Host(key).Drive) && Snapshot(key).State == MountState.Mounted;

    public string? ShownFailure(string key) => Orchestrator.Current.ProvisioningFailuresByHost.GetValueOrDefault(key);

    /// <summary>What no order of events may break, over everything that has happened: every mount was of the
    /// machine the supervisor had just probed (R1), and Mounting was entered only from Ready (I1).</summary>
    public void AssertSafe()
    {
        Require(Rcd.Wrong.Count == 0, () => Explain(string.Join(Environment.NewLine, Rcd.Wrong)));
        if (start is null)
        {
            return;
        }

        foreach (var entry in Supervisor.GetTransitionHistory().Where(t => t.To == MountState.Mounting))
        {
            Require(entry.From == MountState.Ready, () => Explain($"{entry.HostKey} entered Mounting from {entry.From}"));
        }
    }

    /// <summary>Everything ended on the newest config: the remotes (in rcd and in its file), the supervisor, the
    /// drives, the fragment and what the user is told.</summary>
    public void AssertEverythingIsTheNewest(params string[] unlessUserMounts)
    {
        AssertSafe();
        var readiness = Orchestrator.Current;
        Require(readiness.RcloneHealthy, () => Explain("readiness says rclone is not healthy"));
        Require(
            readiness.ProvisioningFailuresByHost.Count == 0,
            () => Explain($"still shown as failed: {string.Join(", ", readiness.ProvisioningFailuresByHost)}"));
        Require(readiness.TerminalFragmentWritten && readiness.TerminalFragmentFaultMessage is null, () => Explain("the fragment is shown as failed"));
        Require(ReferenceEquals(Fragment.OnDisk, Store.Current), () => Explain("the fragment is not the newest config's"));

        Require(
            Machines.Select(m => m.Key).ToHashSet().SetEquals(Supervisor.GetSnapshot().Select(s => s.HostKey)),
            () => Explain($"the supervisor's hosts are not the config's: {string.Join(", ", Machines.Select(m => m.Key))}"));
        foreach (var machine in Machines)
        {
            Require(machine.At == Rcd.Remote(machine.Key), () => Explain($"the remote of {machine.Key} is not the newest"));
            Require(machine.At == Rcd.InFile(machine.Key), () => Explain($"rclone.conf is not the newest for {machine.Key}"));
            var up = Rcd.Up.SingleOrDefault(m => m.Key == machine.Key);
            Require(up is null || up.Shows == machine.At, () => Explain($"{machine.Drive} shows {up?.Shows}"));
            if (machine.Mode == MountMode.Persistent)
            {
                Require(IsMountedRight(machine.Key), () => Explain($"{machine.Key} is not mounted ({Snapshot(machine.Key).State})"));
            }
            else if (up is null && !unlessUserMounts.Contains(machine.Key))
            {
                Require(Snapshot(machine.Key).State == MountState.Ready, () => Explain($"{machine.Key} is {Snapshot(machine.Key).State}"));
            }
        }

        Require(Rcd.Up.All(m => Machines.Any(x => x.Key == m.Key)), () => Explain("a drive of a host that is no longer configured"));
    }

    private static void Require(bool holds, Func<string> otherwise)
    {
        if (!holds)
        {
            Assert.Fail(otherwise());
        }
    }

    public string Explain(string problem) => string.Join(
        Environment.NewLine,
        [
            problem,
            "--- what happened ---",
            Rcd.Dump(),
            "--- held ---",
            .. Gates.Held.Select(g => g.Point),
            "--- hosts ---",
            .. !Started ? ["(starting)"] : Supervisor.GetSnapshot().Select(s => $"{s.HostKey} {s.State} {s.Drive} ({s.LastTransitionTrigger}) shown: {ShownFailure(s.HostKey)}"),
        ]);

    public async ValueTask DisposeAsync()
    {
        Rcd.End();
        Gates.ReleaseAll(forGood: true);
        if (start is not null)
        {
            await start.WaitAsync(Guard);
            await Orchestrator.StopAsync(CancellationToken.None).WaitAsync(Guard);
        }

        await Orchestrator.DisposeAsync();
        await services.DisposeAsync();
        Directory.Delete(root, recursive: true);
    }

    private int Transitions => start is null ? 0 : Supervisor.GetTransitionHistory() is { Count: > 0 } h ? HashCode.Combine(h.Count, h[0]) : 0;

    private bool ChannelIsHeld => Gates.Held.Any(g => OnTheChannel.Any(p => g.Point.StartsWith(p, StringComparison.Ordinal)));

    /// <summary>
    /// R1. The definition the supervisor holds is the one it last probed for this host. The stated residual risk
    /// is excepted and nothing else: a rewrite to the NEWEST definition that lands between the last check and
    /// rcd reading the remote mounts the newest machine, and that drive is drained when the edit is applied.
    /// </summary>
    private string? Judge(string key, Address shows)
    {
        var held = Probe.LastAsked(key);
        var newest = Store.Current.Hosts.TryGetValue(key, out var h) ? new Address(h.Hostname, h.Port, h.User, h.IdentityFile) : null;
        return held is { } probed && (probed.Hostname, probed.Port) == (shows.Hostname, shows.Port) || shows == newest
            ? null
            : $"{key} was mounted showing {RcdDouble.Show(shows)}; the supervisor holds {held?.Hostname}:{held?.Port}, the newest is {(newest is null ? "none" : RcdDouble.Show(newest))}";
    }
}

/// <summary>The Terminal fragment as one variable: whose config is on disk. A write can be held or made to fail.
/// It says when two writes overlap, which would let the older one finish last.</summary>
internal sealed class FragmentDouble : IFragmentWriter
{
    private readonly object sync = new();
    private Exception? failure;
    private TaskCompletionSource? hold;
    private int running;

    public BosunConfig? OnDisk { get; private set; }

    public int Started { get; private set; }

    public int MostAtOnce { get; private set; }

    public Action? OnStart { get; set; }

    public void Fail(string reason)
    {
        lock (sync)
        {
            failure = new IOException(reason);
        }
    }

    public void Mend()
    {
        lock (sync)
        {
            failure = null;
        }
    }

    /// <summary>The next write stays open until <see cref="Release"/>.</summary>
    public void HoldNext()
    {
        lock (sync)
        {
            hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void Release()
    {
        TaskCompletionSource? held;
        lock (sync)
        {
            held = hold;
            hold = null;
        }

        held?.TrySetResult();
    }

    public async Task WriteAsync(BosunConfig config, CancellationToken cancellationToken = default)
    {
        Task? wait;
        lock (sync)
        {
            if (++Started > RcdDouble.CallLimit)
            {
                throw new InvalidOperationException("the fragment is written over and over without a wait");
            }

            MostAtOnce = Math.Max(MostAtOnce, ++running);
            wait = hold?.Task;
        }

        try
        {
            OnStart?.Invoke();
            if (wait is not null)
            {
                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            lock (sync)
            {
                if (failure is not null)
                {
                    throw failure;
                }

                OnDisk = config;
            }
        }
        finally
        {
            lock (sync)
            {
                running--;
            }
        }
    }
}
