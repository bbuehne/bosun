using System.Collections.Concurrent;
using Bosun.Configuration;
using Bosun.Health;
using Bosun.Hosting;
using Bosun.Rclone;
using Bosun.Rclone.Process;
using Bosun.Supervisor;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.SessionMonitor.Fakes;
using Bosun.Tests.Supervisor.Fakes;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor.Independent.StuckMountCalls;

/// <summary>What the next <c>mount/listmounts</c> call does.</summary>
public enum ListMountsMode
{
    /// <summary>rcd answers with its mount table.</summary>
    Answer,

    /// <summary>The call times out (<see cref="RcloneRcTimeoutException"/>): rcd's mount lock is held.</summary>
    Timeout,

    /// <summary>Connection refused (<see cref="HttpRequestException"/>): rcd is down.</summary>
    ConnectionRefused,

    /// <summary>rcd answered with an HTTP error (<see cref="RcloneRcException"/>, status 500).</summary>
    HttpError,

    /// <summary>rcd answered 2xx with a body that cannot be used (<see cref="RcloneRcException"/>, no status).</summary>
    UnusableResponse,
}

/// <summary>
/// Independent rig for the bs-92d spec tests (ADR-020's bs-92d amendment; ARCHITECTURE §4 rule 4 and
/// Reconciliation). Written from the spec by the test author, not from the implementer's tests. A real
/// <see cref="MountSupervisor"/> on fakes and a <see cref="FakeTimeProvider"/>: no real rclone, drive
/// letter, process, Terminal fragment or <c>%LOCALAPPDATA%</c> path is touched.
/// </summary>
/// <remarks>
/// <para>
/// <b>Time.</b> The reconciliation tick is the supervisor's own 30-second periodic timer, armed by
/// <c>StartAsync</c> at <see cref="StartedAt"/>, so tick k fires at <see cref="TickAt"/>(k). The clock is
/// stepped one second at a time and the channel pumped after each second, so every re-arming one-shot
/// (drain retries) runs in the window it belongs to. The pump runs on the thread pool with a bound, so a
/// step that blocks fails rather than hangs; only one pump ever runs at a time.
/// </para>
/// <para>
/// <b>Restart requests.</b> An automatic restart is fired off the channel. A request is recorded at the
/// pump in which a new off-channel restart task appeared, at the (frozen) clock of that pump, and the pump
/// then waits (bounded) until the restarter has really been entered, so <see cref="Requests"/> is the
/// count of genuine <see cref="IRcloneProcessRestarter.RestartAsync"/> calls, with their times. Unless the
/// call was told to hold, the pump also waits for the restart to finish and pumps again, so the outcome
/// it posts back to the channel is processed in the same step.
/// </para>
/// <para>
/// <b>Invariant guard.</b> Every <c>mount/mount</c> is checked: the mounting host must have reached
/// <c>Mounting</c> from <c>Ready</c> (rule 1, I1) and have had a pre-mount deep probe since its previous
/// mount call (rule 2, I1).
/// </para>
/// </remarks>
internal sealed class StuckMountCallsRig
{
    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(20);

    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan TenMinutes = TimeSpan.FromMinutes(10);

    private Task? lastSeenRestartTask;

    public StuckMountCallsRig(params HostConfig[] hosts)
    {
        Time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 8, 0, 0, TimeSpan.Zero));
        HealthService = new AppHealthService(Time, new AppHealthOptions { StartupGracePeriod = TimeSpan.Zero });

        // rcd itself is up and answering its liveness checks: the bs-92d case (its mount calls hang).
        HealthService.ObserveRclone(RcloneProcessStatus.Healthy, RcloneProcessFaultKind.None, null);
        Health = new RecordingHealth(HealthService, Time);
        Rclone = new ScriptedListMountsClient(Inner, Probe, Time);
        Supervisor = new MountSupervisor(
            new FakeHostConfigStore(HostFixtures.Build(HostFixtures.Global(), hosts)),
            Rclone,
            Probe,
            DriveTypes,
            Time,
            Log,
            () =>
            {
                FactoryCalls.Add(Now);
                return RestarterAvailable ? Restarter : null;
            },
            Health);
        Rclone.Supervisor = Supervisor;
    }

    public FakeTimeProvider Time { get; }

    public FakeProbe Probe { get; } = new();

    public FakeRcloneMountClient Inner { get; } = new();

    public ScriptedListMountsClient Rclone { get; }

    public FakeDriveTypeReader DriveTypes { get; } = new();

    public ScriptedRcloneRestarter Restarter { get; } = new();

    public bool RestarterAvailable { get; set; } = true;

    public AppHealthService HealthService { get; }

    public RecordingHealth Health { get; }

    public CapturingLogger<MountSupervisor> Log { get; } = new();

    public MountSupervisor Supervisor { get; }

    /// <summary>Times the supervisor asked the factory for a restarter (diagnostic only).</summary>
    public List<DateTimeOffset> FactoryCalls { get; } = [];

    /// <summary>Clock at each automatic restart request (see the class remarks).</summary>
    public List<DateTimeOffset> Requests { get; } = [];

    public DateTimeOffset StartedAt { get; private set; }

    public DateTimeOffset Now => Time.GetUtcNow();

    public DateTimeOffset TickAt(int k) => StartedAt + (Tick * k);

    /// <summary>The first reconciliation tick at or after <paramref name="t"/>.</summary>
    public DateTimeOffset FirstTickAtOrAfter(DateTimeOffset t)
    {
        var k = (int)Math.Ceiling((t - StartedAt).TotalSeconds / Tick.TotalSeconds);
        return TickAt(Math.Max(k, 1));
    }

    /// <summary>The first reconciliation tick strictly after <paramref name="t"/>.</summary>
    public DateTimeOffset FirstTickAfter(DateTimeOffset t)
    {
        var tick = FirstTickAtOrAfter(t);
        return tick == t ? tick + Tick : tick;
    }

    public HealthIssue? Issue =>
        HealthService.Current.Issues.SingleOrDefault(i => i.Code == HealthIssueCodes.MountCallsStuck);

    public HealthIssue? DrainIssue =>
        HealthService.Current.Issues.SingleOrDefault(i => i.Code == HealthIssueCodes.MountDrainStuck);

    public bool IssueEverReported => Health.Reports.Any(r => r.Code == HealthIssueCodes.MountCallsStuck);

    public async Task StartAsync()
    {
        StartedAt = Now;
        await RunAsync(() => Supervisor.StartAsync());
    }

    /// <summary>Queues <paramref name="operation"/>, pumps until it and what it chains into has run, then
    /// awaits its own task so an exception surfaces.</summary>
    public async Task RunAsync(Func<Task> operation)
    {
        var task = operation();
        await PumpAsync();
        await task.WaitAsync(Guard);
        await PumpAsync();
    }

    /// <summary>Runs the channel pump on the thread pool, bounded, so a channel step that blocks (for
    /// instance waiting synchronously on the restart) fails the test instead of hanging it.</summary>
    private Task DrainChannelAsync() => Task.Run(() => Supervisor.DrainAsync()).WaitAsync(Guard);

    public async Task PumpAsync()
    {
        await DrainChannelAsync();
        var task = Supervisor.LastStuckDrainRestartTask;
        if (task is null || ReferenceEquals(task, lastSeenRestartTask))
        {
            return;
        }

        lastSeenRestartTask = task;
        Requests.Add(Now);
        await Restarter.WaitForCallsAsync(Requests.Count).WaitAsync(Guard);
        if (!Restarter.LastCallHeld)
        {
            await task.WaitAsync(Guard);
            await DrainChannelAsync();
        }
    }

    /// <summary>After a held restart has been released: waits for it to finish and processes the outcome it
    /// posted to the channel.</summary>
    public async Task SettleRestartAsync()
    {
        var task = Supervisor.LastStuckDrainRestartTask;
        Assert.NotNull(task);
        await task.WaitAsync(Guard);
        await DrainChannelAsync();
    }

    public async Task StepAsync(TimeSpan total)
    {
        var steps = (int)Math.Ceiling(total.TotalSeconds);
        for (var i = 0; i < steps; i++)
        {
            Time.Advance(TimeSpan.FromSeconds(1));
            await PumpAsync();
        }
    }

    public Task StepToAsync(DateTimeOffset target) =>
        target > Now ? StepAsync(target - Now) : Task.CompletedTask;

    /// <summary>Steps to tick k (inclusive: tick k has run when this returns).</summary>
    public Task StepToTickAsync(int k) => StepToAsync(TickAt(k));

    /// <summary>Steps one second at a time until <paramref name="condition"/> holds, at most
    /// <paramref name="limit"/>.</summary>
    public async Task<bool> StepUntilAsync(Func<bool> condition, TimeSpan limit)
    {
        var steps = (int)Math.Ceiling(limit.TotalSeconds);
        for (var i = 0; i < steps && !condition(); i++)
        {
            Time.Advance(TimeSpan.FromSeconds(1));
            await PumpAsync();
        }

        return condition();
    }

    /// <summary>Starts a user unmount of a mounted host and steps until its drain escalates to the forced
    /// unmount (the step in which two unmount calls are made). Returns the escalation time.</summary>
    public async Task<DateTimeOffset> UnmountAndWaitForEscalationAsync(string key, string drive)
    {
        await RunAsync(() => Supervisor.RequestUnmountAsync(key));
        Assert.Equal(MountState.Draining, State(key));
        for (var i = 0; i < 60; i++)
        {
            var before = Inner.UnmountCallCountFor(drive);
            await StepAsync(TimeSpan.FromSeconds(1));
            if (Inner.UnmountCallCountFor(drive) - before >= 2)
            {
                return Now;
            }
        }

        throw new Xunit.Sdk.XunitException($"The drain at {drive} never escalated within 60 s");
    }

    /// <summary>Every unmount at <paramref name="drive"/> from now on leaves it listed.</summary>
    public void StickUnmount(string drive) => Inner.ConfirmUnmountAfterCall(drive, int.MaxValue);

    /// <summary>The next unmount at <paramref name="drive"/> removes it.</summary>
    public void UnstickUnmountOnNextCall(string drive) =>
        Inner.ConfirmUnmountAfterCall(drive, Inner.UnmountCallCountFor(drive) + 1);

    public HostMountSnapshot Snapshot(string key) => Supervisor.GetSnapshot().Single(h => h.HostKey == key);

    public MountState State(string key) => Snapshot(key).State;

    public bool AnyDraining => Supervisor.GetSnapshot().Any(h => h.State == MountState.Draining);

    public void AssertNothingReachedMountingExceptFromReady()
    {
        var bad = Supervisor.GetTransitionHistory()
            .Where(e => e.To == MountState.Mounting && e.From != MountState.Ready)
            .ToList();
        Assert.True(bad.Count == 0, "Entered Mounting from a state other than Ready: " +
            string.Join("; ", bad.Select(e => $"{e.HostKey} {e.From}->{e.To} ({e.Trigger})")));
    }

    public void AssertNoGuardViolations() =>
        Assert.True(Rclone.Violations.Count == 0, "Guard violations: " + string.Join(" | ", Rclone.Violations));

    /// <summary>Every report and clear of an issue code, with times, one per line, for failure messages.</summary>
    public string IssueHistory(string code = HealthIssueCodes.MountCallsStuck) =>
        string.Join(Environment.NewLine, Health.Events.Where(e => e.Code == code)
            .Select(e => $"  {Describe(e.At)} {(e.Cleared ? "CLEARED" : e.Detail)}"));

    /// <summary>Asserts exactly <paramref name="expected"/> automatic restart requests so far, and that the
    /// restarter saw the same number of calls (a second request that started in the same pump as the first
    /// would show up as an extra call).</summary>
    public void AssertRequests(int expected, string because)
    {
        Assert.True(Requests.Count == expected,
            $"{because}: expected {expected} automatic restart request(s), saw {Requests.Count} at " +
            $"[{string.Join(", ", Requests.Select(r => $"+{(r - StartedAt).TotalSeconds:0}s"))}]");
        Assert.True(Restarter.Calls == expected,
            $"{because}: the restarter was called {Restarter.Calls} time(s), expected {expected}");
    }

    public string Describe(DateTimeOffset t) => $"+{(t - StartedAt).TotalSeconds:0}s";
}

/// <summary>Over <see cref="FakeRcloneMountClient"/>: <c>mount/listmounts</c> behaves as <see cref="Mode"/>
/// says (and can be held open once), every listmounts outcome is recorded with its time, and every
/// <c>mount/mount</c> is checked against I1.</summary>
internal sealed class ScriptedListMountsClient(FakeRcloneMountClient inner, FakeProbe probe, FakeTimeProvider time) : IRcloneClient
{
    private readonly Dictionary<string, int> preMountProbesAtLastMount = new(StringComparer.Ordinal);
    private TaskCompletionSource<ListMountsMode>? hold;

    public MountSupervisor? Supervisor { get; set; }

    public ListMountsMode Mode { get; set; } = ListMountsMode.Answer;

    public ConcurrentQueue<(DateTimeOffset At, ListMountsMode Outcome)> ListMountsLog { get; } = new();

    public List<string> Violations { get; } = [];

    /// <summary>Holds the next listmounts call open, ignoring its token, until the returned source is set;
    /// it then behaves as the mode it was released with.</summary>
    public TaskCompletionSource<ListMountsMode> HoldNextListMounts() =>
        hold = new TaskCompletionSource<ListMountsMode>(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<IReadOnlyList<RcloneMountInfo>> ListMountsAsync(CancellationToken cancellationToken)
    {
        var mode = Mode;
        if (Interlocked.Exchange(ref hold, null) is { } held)
        {
            mode = await held.Task.ConfigureAwait(false);
        }

        ListMountsLog.Enqueue((time.GetUtcNow(), mode));
        return mode switch
        {
            ListMountsMode.Answer => await inner.ListMountsAsync(cancellationToken).ConfigureAwait(false),
            ListMountsMode.Timeout => throw new RcloneRcTimeoutException("mount/listmounts", TimeSpan.FromSeconds(10)),
            ListMountsMode.ConnectionRefused => throw new HttpRequestException(
                "No connection could be made because the target machine actively refused it."),
            ListMountsMode.HttpError => throw new RcloneRcException("mount/listmounts", 500, "rc returned HTTP 500"),
            ListMountsMode.UnusableResponse => throw new RcloneRcException("mount/listmounts", null, "rc response was not valid JSON"),
            _ => throw new InvalidOperationException(mode.ToString()),
        };
    }

    public Task<RcloneMountResult> MountAsync(RcloneMountRequest request, CancellationToken cancellationToken)
    {
        if (Supervisor is { } supervisor)
        {
            var mounting = supervisor.GetSnapshot()
                .Where(h => h.State == MountState.Mounting
                    && string.Equals(h.Drive, request.MountPoint, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (mounting.Count != 1)
            {
                Violations.Add($"mount/mount at {request.MountPoint} with {mounting.Count} host(s) Mounting there");
            }
            else
            {
                var key = mounting[0].HostKey;
                var last = supervisor.GetTransitionHistory().FirstOrDefault(e => e.HostKey == key);
                if (last is null || last.From != MountState.Ready || last.To != MountState.Mounting)
                {
                    Violations.Add($"{key} mounted without Ready->Mounting (last: {last?.From}->{last?.To})");
                }

                var probes = probe.PreMountProbeCalls.Count(k => k == key);
                var before = preMountProbesAtLastMount.TryGetValue(key, out var p) ? p : 0;
                if (probes <= before)
                {
                    Violations.Add($"{key} mounted {request.MountPoint} with no fresh pre-mount deep probe");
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

    public Task<IReadOnlyList<RcloneListItem>> ListAsync(string fs, string remote, CancellationToken cancellationToken) =>
        inner.ListAsync(fs, remote, cancellationToken);

    public Task<IReadOnlyList<string>> ListVfsAsync(CancellationToken cancellationToken) => inner.ListVfsAsync(cancellationToken);

    public Task<RcloneVfsStats> GetVfsStatsAsync(string fs, CancellationToken cancellationToken) => inner.GetVfsStatsAsync(fs, cancellationToken);

    public Task<IReadOnlyList<RcloneVfsQueueItem>> GetVfsQueueAsync(string fs, CancellationToken cancellationToken) =>
        inner.GetVfsQueueAsync(fs, cancellationToken);

    public Task RefreshVfsAsync(string fs, CancellationToken cancellationToken) => inner.RefreshVfsAsync(fs, cancellationToken);
}

/// <summary>A restarter that never starts a process. Each call takes the next scripted behaviour (default:
/// returns healthy at once): hold until released, report not healthy, or throw.</summary>
internal sealed class ScriptedRcloneRestarter : IRcloneProcessRestarter
{
    private readonly object gate = new();
    private readonly Queue<Func<Task<bool>>> script = new();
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

    /// <summary>Whether the most recent call was told to hold.</summary>
    public bool LastCallHeld { get; private set; }

    public TaskCompletionSource<bool> HoldNextCall()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            script.Enqueue(() => tcs.Task);
        }

        return tcs;
    }

    public void NextCallReturns(bool healthy)
    {
        lock (gate)
        {
            script.Enqueue(() => Task.FromResult(healthy));
        }
    }

    public void NextCallThrows(Exception ex)
    {
        lock (gate)
        {
            script.Enqueue(() => Task.FromException<bool>(ex));
        }
    }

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

    public Task<bool> RestartAsync(CancellationToken cancellationToken = default)
    {
        Func<Task<bool>>? behaviour;
        lock (gate)
        {
            behaviour = script.Count > 0 ? script.Dequeue() : null;
            var task = behaviour?.Invoke();
            LastCallHeld = task is { IsCompleted: false };
            calls++;
            foreach (var w in waiters.Where(w => calls >= w.Count).ToList())
            {
                w.Signal.TrySetResult();
                waiters.Remove(w);
            }

            return task ?? Task.FromResult(true);
        }
    }
}

/// <summary>Forwards to <see cref="AppHealthService"/> and records every report and clear, with its time,
/// so a test can see the whole wording history of an issue, not only its final state.</summary>
internal sealed class RecordingHealth(AppHealthService inner, TimeProvider time) : IAppHealthReporter
{
    private readonly ConcurrentQueue<HealthEvent> events = new();

    public IReadOnlyList<HealthEvent> Events => events.ToArray();

    public IReadOnlyList<HealthEvent> Reports => Events.Where(e => !e.Cleared).ToList();

    public void ReportIssue(string code, HealthLevel severity, string title, string detail)
    {
        events.Enqueue(new HealthEvent(time.GetUtcNow(), code, false, severity, title, detail));
        inner.ReportIssue(code, severity, title, detail);
    }

    public void ClearIssue(string code)
    {
        events.Enqueue(new HealthEvent(time.GetUtcNow(), code, true, null, null, null));
        inner.ClearIssue(code);
    }

    public void ObserveRclone(RcloneProcessStatus status, RcloneProcessFaultKind faultKind, string? message) =>
        inner.ObserveRclone(status, faultKind, message);

    public void ObserveStartup(StartupReadiness readiness) => inner.ObserveStartup(readiness);

    public void ObserveSupervisorLoop(bool started, bool isRunning) => inner.ObserveSupervisorLoop(started, isRunning);

    public void BeginShutdown() => inner.BeginShutdown();

    internal sealed record HealthEvent(
        DateTimeOffset At, string Code, bool Cleared, HealthLevel? Severity, string? Title, string? Detail);
}
