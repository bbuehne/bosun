using Bosun.Configuration;
using Bosun.Health;
using Bosun.Supervisor;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.SessionMonitor.Fakes;
using Bosun.Tests.Supervisor.Fakes;

namespace Bosun.Tests.Supervisor.Support;

/// <summary>
/// Wires a <see cref="MountSupervisor"/> to fakes + <see cref="FakeTimeProvider"/> and gives tests
/// a deterministic way to drive it: every stimulus (a command, or advancing the fake clock) is
/// followed by draining the supervisor's internal channel (<c>MountSupervisor.DrainAsync</c>) so
/// assertions never race the state machine -- no sleeps, no real clock, matching CLAUDE.md's
/// worktree-safety rules and the synchronous-continuation testing style already established by
/// <c>HostProbe</c>/<c>RcloneProcessService</c> tests.
/// </summary>
internal sealed class SupervisorHarness
{
    public FakeTimeProvider Time { get; }

    public FakeProbe Probe { get; } = new();

    public FakeRcloneMountClient Rclone { get; } = new();

    /// <summary>Reports <c>Network</c> for every drive unless a test says otherwise (bs-dtk).</summary>
    public FakeDriveTypeReader DriveTypes { get; } = new();

    /// <summary>The rclone restarts the supervisor asked for (bs-7nc); no process is ever started.</summary>
    public FakeRcloneRestarter Restarter { get; } = new();

    /// <summary>False models "rclone is not managed by this process": the supervisor is handed no restarter.</summary>
    public bool RestarterAvailable { get; set; } = true;

    /// <summary>The real health model on the fake clock, so a test reads the issue a user would see.</summary>
    public AppHealthService Health { get; }

    public MountSupervisor Supervisor { get; }

    /// <summary>Records every log call the supervisor makes (bs-x57: tests assert on severity).</summary>
    public CapturingLogger<MountSupervisor> Log { get; } = new();

    public SupervisorHarness(BosunConfig config, DateTimeOffset? start = null)
    {
        Time = new FakeTimeProvider(start);
        var configStore = new FakeHostConfigStore(config);
        Health = new AppHealthService(Time, new AppHealthOptions { StartupGracePeriod = TimeSpan.Zero });
        Supervisor = new MountSupervisor(configStore, Rclone, Probe, DriveTypes, Time, Log, () => RestarterAvailable ? Restarter : null, Health);
    }

    /// <summary>Enqueues <paramref name="operation"/>, drains the channel until the resulting work
    /// (and everything it chains into) has run, then awaits the operation's own task so any
    /// exception surfaces to the caller.</summary>
    public async Task RunAsync(Func<Task> operation)
    {
        var task = operation();
        await Supervisor.DrainAsync();
        await task;
    }

    public Task StartAsync() => RunAsync(() => Supervisor.StartAsync());

    /// <summary>Advances the fake clock (firing every timer due within the advance, per
    /// <see cref="FakeTimeProvider.Advance"/>) then drains the channel so every action those
    /// timers enqueued -- and anything IT chains into -- has actually run before returning.</summary>
    public async Task AdvanceAsync(TimeSpan delta)
    {
        Time.Advance(delta);
        await Supervisor.DrainAsync();
    }

    /// <summary>The stuck-drain issue (bs-7nc), or null when none is showing.</summary>
    public HealthIssue? StuckDrainIssue =>
        Health.Current.Issues.SingleOrDefault(i => i.Code == HealthIssueCodes.MountDrainStuck);

    /// <summary>The stuck-mount-calls issue (bs-92d), or null when none is showing.</summary>
    public HealthIssue? MountCallsStuckIssue =>
        Health.Current.Issues.SingleOrDefault(i => i.Code == HealthIssueCodes.MountCallsStuck);

    public HostMountSnapshot Snapshot(string hostKey) =>
        Supervisor.GetSnapshot().Single(h => h.HostKey == hostKey);
}
