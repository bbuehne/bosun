using Bosun.Configuration;
using Bosun.Health;
using Bosun.Rclone;
using Bosun.Rclone.Process;
using Bosun.Supervisor;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.SessionMonitor.Fakes;
using Bosun.Tests.Supervisor.Fakes;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor.Bs7ncSpec;

/// <summary>
/// Independent rig for the bs-7nc spec tests (test-author, written from the spec, not from the
/// implementer's tests). Wires a real <see cref="MountSupervisor"/> to fakes on a
/// <see cref="FakeTimeProvider"/>: no real rclone, no drive letters, no process is ever started.
/// </summary>
/// <remarks>
/// <para>
/// <b>Restart counting.</b> The supervisor gets its restarter from a factory each time it wants one
/// (it must: the restarter is absent when rclone is not managed by this process, and that can change).
/// The factory runs on the supervisor's channel, synchronously, so <see cref="RestartRequests"/> is a
/// deterministic count of requests at any moment. The restart itself runs off the channel on the thread
/// pool; <see cref="WaitForRestartCallsAsync"/> cross-checks that each request really reached the
/// restarter.
/// </para>
/// <para>
/// <b>Invariant guard.</b> Every <c>mount/mount</c> goes through <see cref="GuardedRcloneClient"/>, which
/// records a violation if another host is <c>Draining</c> at the same letter at that moment (bs-7nc rule
/// 1 amendment), or if the mounting host did not arrive in <c>Mounting</c> from <c>Ready</c> (rule 1, I1),
/// or if no pre-mount deep probe ran for it since its last mount call (rule 2, I1).
/// </para>
/// </remarks>
internal sealed class Bs7ncRig
{
    private int restartRequests;

    public FakeTimeProvider Time { get; }

    public FakeProbe Probe { get; } = new();

    public FakeRcloneMountClient Rclone { get; } = new();

    public FakeDriveTypeReader DriveTypes { get; } = new();

    public ScriptedRestarter Restarter { get; } = new();

    /// <summary>False: the factory hands the supervisor no restarter (rclone not managed here).</summary>
    public bool RestarterAvailable { get; set; } = true;

    /// <summary>When set, getting the restarter throws this (a wiring fault).</summary>
    public Exception? FactoryThrows { get; set; }

    public AppHealthService Health { get; }

    public CapturingLogger<MountSupervisor> Log { get; } = new();

    public MountSupervisor Supervisor { get; }

    public GuardedRcloneClient Guard { get; }

    /// <summary>Times the supervisor asked the factory for a restarter (one per restart request).</summary>
    public int RestartRequests => Volatile.Read(ref restartRequests);

    public Bs7ncRig(BosunConfig config)
    {
        Time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero));
        Health = new AppHealthService(Time, new AppHealthOptions { StartupGracePeriod = TimeSpan.Zero });
        Guard = new GuardedRcloneClient(Rclone, Probe);
        Supervisor = new MountSupervisor(
            new FakeHostConfigStore(config),
            Guard,
            Probe,
            DriveTypes,
            Time,
            Log,
            () =>
            {
                Interlocked.Increment(ref restartRequests);
                if (FactoryThrows is { } ex)
                {
                    throw ex;
                }

                return RestarterAvailable ? Restarter : null;
            },
            Health);
        Guard.Supervisor = Supervisor;
    }

    public DateTimeOffset Now => Time.GetUtcNow();

    public async Task RunAsync(Func<Task> operation)
    {
        var task = operation();
        await Supervisor.DrainAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    public Task StartAsync() => RunAsync(() => Supervisor.StartAsync());

    /// <summary>Advances the clock one second at a time, draining the channel after each, so every
    /// one-shot retry timer that re-arms itself actually gets to run inside the window (a single big
    /// <see cref="FakeTimeProvider.Advance"/> fires a one-shot once, then the step it enqueued only runs
    /// at the drain). The drain is bounded so a deadlock is a failure, not a hung run.</summary>
    public async Task StepAsync(TimeSpan total, Action? afterEachSecond = null)
    {
        var steps = (int)Math.Ceiling(total.TotalSeconds);
        for (var i = 0; i < steps; i++)
        {
            Time.Advance(TimeSpan.FromSeconds(1));
            await Supervisor.DrainAsync().WaitAsync(TimeSpan.FromSeconds(30));
            afterEachSecond?.Invoke();
        }
    }

    /// <summary>Steps until <paramref name="condition"/> holds, at most <paramref name="limit"/>; returns
    /// whether it held.</summary>
    public async Task<bool> StepUntilAsync(Func<bool> condition, TimeSpan limit)
    {
        var steps = (int)Math.Ceiling(limit.TotalSeconds);
        for (var i = 0; i < steps; i++)
        {
            if (condition())
            {
                return true;
            }

            Time.Advance(TimeSpan.FromSeconds(1));
            await Supervisor.DrainAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }

        return condition();
    }

    /// <summary>One big jump (a machine asleep): timers fire, the channel is drained once.</summary>
    public async Task JumpAsync(TimeSpan delta)
    {
        Time.Advance(delta);
        await Supervisor.DrainAsync().WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>Waits (bounded, real time only as a hang guard) until the restarter has been called
    /// <paramref name="count"/> times.</summary>
    public Task WaitForRestartCallsAsync(int count) => Restarter.WaitForCallsAsync(count).WaitAsync(TimeSpan.FromSeconds(10));

    public HostMountSnapshot Snapshot(string key) => Supervisor.GetSnapshot().Single(h => h.HostKey == key);

    public HostMountSnapshot? TrySnapshot(string key) => Supervisor.GetSnapshot().SingleOrDefault(h => h.HostKey == key);

    public HealthIssue? StuckIssue =>
        Health.Current.Issues.SingleOrDefault(i => i.Code == HealthIssueCodes.MountDrainStuck);

    /// <summary>Makes every unmount at <paramref name="drive"/> from now on fail to take the mount away
    /// (rcd stuck holding its mount lock): the calls return, listmounts still lists the drive.</summary>
    public void StickUnmount(string drive) => Rclone.ConfirmUnmountAfterCall(drive, int.MaxValue);

    /// <summary>The next unmount call at <paramref name="drive"/> succeeds and removes the mount.</summary>
    public void UnstickUnmountOnNextCall(string drive) =>
        Rclone.ConfirmUnmountAfterCall(drive, Rclone.UnmountCallCountFor(drive) + 1);

    /// <summary>Every transition into Mounting came from Ready (rule 1, I1).</summary>
    public void AssertNothingReachedMountingExceptFromReady()
    {
        var bad = Supervisor.GetTransitionHistory()
            .Where(e => e.To == MountState.Mounting && e.From != MountState.Ready)
            .ToList();
        Assert.True(bad.Count == 0, "Entered Mounting from a state other than Ready: " +
            string.Join("; ", bad.Select(e => $"{e.HostKey} {e.From}->{e.To} ({e.Trigger})")));
    }

    public void AssertNoGuardViolations() =>
        Assert.True(Guard.Violations.Count == 0, "Guard violations: " + string.Join(" | ", Guard.Violations));

    public bool HadTransition(string key, MountState from, MountState to) =>
        Supervisor.GetTransitionHistory().Any(e => e.HostKey == key && e.From == from && e.To == to);
}

/// <summary>A restarter that never starts a process. Records calls; optional gate holds a restart open;
/// optional exception makes it fail; optional callback runs inside the restart (on the thread pool),
/// e.g. to call back into the supervisor exactly as the production orchestrator does.</summary>
internal sealed class ScriptedRestarter : IRcloneProcessRestarter
{
    private readonly object gate = new();
    private readonly List<(int Count, TaskCompletionSource Signal)> waiters = [];
    private int calls;

    public int Calls
    {
        get
        {
            lock (gate)
            {
                return calls;
            }
        }
    }

    public TaskCompletionSource<bool>? Gate { get; set; }

    public Exception? Throws { get; set; }

    public Func<Task>? Inside { get; set; }

    public Task WaitForCallsAsync(int count)
    {
        lock (gate)
        {
            if (calls >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Add((count, signal));
            return signal.Task;
        }
    }

    public async Task<bool> RestartAsync(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            calls++;
            foreach (var w in waiters.Where(w => calls >= w.Count).ToList())
            {
                w.Signal.TrySetResult();
                waiters.Remove(w);
            }
        }

        if (Throws is not null)
        {
            throw Throws;
        }

        if (Inside is not null)
        {
            await Inside().ConfigureAwait(false);
        }

        return Gate is null || await Gate.Task.ConfigureAwait(false);
    }
}

/// <summary>Delegates to <see cref="FakeRcloneMountClient"/> and checks, at every <c>mount/mount</c>, the
/// invariants that must hold at the instant a mount is made.</summary>
internal sealed class GuardedRcloneClient(FakeRcloneMountClient inner, FakeProbe probe) : IRcloneClient
{
    private readonly Dictionary<string, int> preMountProbesAtLastMount = new(StringComparer.Ordinal);

    public MountSupervisor? Supervisor { get; set; }

    public List<string> Violations { get; } = [];

    public Task<RcloneMountResult> MountAsync(RcloneMountRequest request, CancellationToken cancellationToken)
    {
        if (Supervisor is { } supervisor)
        {
            var snapshot = supervisor.GetSnapshot();
            var mounting = snapshot
                .Where(h => h.State == MountState.Mounting
                    && string.Equals(h.Drive, request.MountPoint, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (mounting.Count != 1)
            {
                Violations.Add($"mount/mount at {request.MountPoint} but {mounting.Count} host(s) are Mounting at that letter");
            }
            else
            {
                var key = mounting[0].HostKey;
                foreach (var other in snapshot.Where(h => h.HostKey != key
                    && h.State == MountState.Draining
                    && string.Equals(h.Drive, request.MountPoint, StringComparison.OrdinalIgnoreCase)))
                {
                    Violations.Add($"{key} mounted {request.MountPoint} while {other.HostKey} was Draining that letter");
                }

                var last = supervisor.GetTransitionHistory().FirstOrDefault(e => e.HostKey == key);
                if (last is null || last.From != MountState.Ready || last.To != MountState.Mounting)
                {
                    Violations.Add($"{key} mounted without a Ready->Mounting transition (last: {last?.From}->{last?.To})");
                }

                var probes = probe.PreMountProbeCalls.Count(k => k == key);
                var before = preMountProbesAtLastMount.TryGetValue(key, out var p) ? p : 0;
                if (probes <= before)
                {
                    Violations.Add($"{key} mounted {request.MountPoint} with no pre-mount deep probe since its last mount call");
                }

                preMountProbesAtLastMount[key] = probes;
            }
        }

        return inner.MountAsync(request, cancellationToken);
    }

    public Task<RcloneVersionInfo> GetVersionAsync(CancellationToken cancellationToken) => inner.GetVersionAsync(cancellationToken);

    public Task NoopAuthAsync(CancellationToken cancellationToken) => inner.NoopAuthAsync(cancellationToken);

    public Task CreateConfigAsync(string remoteName, string type, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken) =>
        inner.CreateConfigAsync(remoteName, type, parameters, cancellationToken);

    public Task<IReadOnlyDictionary<string, string>?> GetConfigAsync(string remoteName, CancellationToken cancellationToken) =>
        inner.GetConfigAsync(remoteName, cancellationToken);

    public Task UnmountAsync(string mountPoint, CancellationToken cancellationToken) => inner.UnmountAsync(mountPoint, cancellationToken);

    public Task<IReadOnlyList<RcloneMountInfo>> ListMountsAsync(CancellationToken cancellationToken) => inner.ListMountsAsync(cancellationToken);

    public Task<IReadOnlyList<RcloneListItem>> ListAsync(string fs, string remote, CancellationToken cancellationToken) =>
        inner.ListAsync(fs, remote, cancellationToken);

    public Task<IReadOnlyList<string>> ListVfsAsync(CancellationToken cancellationToken) => inner.ListVfsAsync(cancellationToken);

    public Task<RcloneVfsStats> GetVfsStatsAsync(string fs, CancellationToken cancellationToken) => inner.GetVfsStatsAsync(fs, cancellationToken);

    public Task<IReadOnlyList<RcloneVfsQueueItem>> GetVfsQueueAsync(string fs, CancellationToken cancellationToken) =>
        inner.GetVfsQueueAsync(fs, cancellationToken);

    public Task RefreshVfsAsync(string fs, CancellationToken cancellationToken) => inner.RefreshVfsAsync(fs, cancellationToken);
}
