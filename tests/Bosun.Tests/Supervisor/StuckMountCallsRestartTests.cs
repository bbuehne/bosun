using Bosun.Configuration;
using Bosun.Health;
using Bosun.Rclone;
using Bosun.Repair;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;
using Microsoft.Extensions.Logging;

namespace Bosun.Tests.Supervisor;

/// <summary>
/// bs-92d (maintainer decision C, ADR-020's second amendment): <c>rclone rcd</c> holds one lock for every
/// <c>mount/*</c> call, so it can be wedged while no host is draining and bs-7nc's stuck-drain restart has
/// nothing to fire on. The reconciliation's <c>mount/listmounts</c> then times out every tick. Three
/// consecutive timeouts raise <see cref="HealthIssueCodes.MountCallsStuck"/> (Degraded) and request ONE
/// automatic rclone restart, by the same path as bs-7nc and sharing its ten-minute limit. The episode ends
/// at the next <c>mount/listmounts</c> that answers. No state or transition is involved: the host states
/// are never read here, so these tests assert on the issue, the restarter and the logs.
/// Timeline: the reconciliation ticks every 30 s, so the third timeout lands 90 s after the first.
/// </summary>
public sealed class StuckMountCallsRestartTests
{
    private const int TickSeconds = 30;
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(TickSeconds);

    private static RcloneRcTimeoutException Timeout() =>
        new("mount/listmounts", TimeSpan.FromSeconds(10));

    private static SupervisorHarness Harness(params HostConfig[] hosts) =>
        new(HostFixtures.Build(HostFixtures.Global(), hosts));

    /// <summary>A started harness whose reconciliation <c>mount/listmounts</c> times out from now on.</summary>
    private static async Task<SupervisorHarness> TimingOutAsync(params HostConfig[] hosts)
    {
        var harness = Harness(hosts.Length == 0 ? [HostFixtures.OnDemand("archive", drive: "Q:")] : hosts);
        await harness.StartAsync();
        harness.Rclone.MakeListMountsThrow(Timeout());
        return harness;
    }

    private static async Task TicksAsync(SupervisorHarness harness, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await harness.AdvanceAsync(Tick);
        }
    }

    /// <summary>Advances in 5-second steps, the drain's retry cadence, so the drain's own timers run.</summary>
    private static async Task AdvanceSecondsAsync(SupervisorHarness harness, int seconds)
    {
        for (var elapsed = 0; elapsed < seconds; elapsed += 5)
        {
            await harness.AdvanceAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static Task RestartTaskAsync(SupervisorHarness harness) =>
        (harness.Supervisor.LastStuckDrainRestartTask ?? Task.CompletedTask)
            .WaitAsync(TimeSpan.FromSeconds(30)); // fails, not hangs, if the restart task never finishes

    private static async Task StartStuckDrainAsync(SupervisorHarness harness, string key, string drive)
    {
        harness.Rclone.ConfirmUnmountAfterCall(drive, int.MaxValue);
        await harness.RunAsync(() => harness.Supervisor.RequestUnmountAsync(key));
        Assert.Equal(MountState.Draining, harness.Snapshot(key).State);
    }

    // ------------------------------------------------------------------------------------------
    // The trigger
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Two_timeouts_do_nothing_and_the_third_raises_the_issue_and_requests_one_restart()
    {
        var harness = await TimingOutAsync();

        await TicksAsync(harness, 2);
        await RestartTaskAsync(harness);
        Assert.Null(harness.MountCallsStuckIssue);
        Assert.Equal(0, harness.Restarter.Calls);

        await TicksAsync(harness, 1);
        await RestartTaskAsync(harness);

        Assert.Equal(1, harness.Restarter.Calls);
        var issue = harness.MountCallsStuckIssue;
        Assert.NotNull(issue);
        Assert.Equal(HealthLevel.Degraded, issue.Severity);
        Assert.Equal("rclone.mount-calls-stuck", issue.Code);
        Assert.Contains("already mounted may still work", issue.Detail);
        Assert.Contains("restart", issue.Detail);
    }

    [Fact]
    public async Task The_request_is_one_warning_and_the_issue_stays_while_the_timeouts_continue()
    {
        var harness = await TimingOutAsync();

        await TicksAsync(harness, 3 + 20);
        await RestartTaskAsync(harness);

        var entry = Assert.Single(
            harness.Log.Entries,
            e => e.Message.Contains("requesting ONE automatic rclone restart") && e.Message.Contains("mount/listmounts"));
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.NotNull(harness.MountCallsStuckIssue);
    }

    [Fact]
    public async Task Only_consecutive_timeouts_count_a_success_in_between_starts_the_count_again()
    {
        var harness = await TimingOutAsync();

        await TicksAsync(harness, 2);
        harness.Rclone.StopThrowingFromListMounts();
        await TicksAsync(harness, 1);
        harness.Rclone.MakeListMountsThrow(Timeout());
        await TicksAsync(harness, 2);
        Assert.Null(harness.MountCallsStuckIssue);
        Assert.Equal(0, harness.Restarter.Calls);

        await TicksAsync(harness, 1); // the third in a row since the success
        await RestartTaskAsync(harness);
        Assert.NotNull(harness.MountCallsStuckIssue);
        Assert.Equal(1, harness.Restarter.Calls);
    }

    public static TheoryData<Exception> OtherFailures() => new()
    {
        new HttpRequestException("connection refused"),
        new RcloneRcException("mount/listmounts", 500, "rc call to 'mount/listmounts' failed with HTTP 500"),
    };

    [Theory]
    [MemberData(nameof(OtherFailures))]
    public async Task A_failure_that_is_not_a_timeout_ends_the_run_without_counting(Exception other)
    {
        var harness = await TimingOutAsync();

        await TicksAsync(harness, 2);
        harness.Rclone.MakeListMountsThrow(other);
        await TicksAsync(harness, 1);
        harness.Rclone.MakeListMountsThrow(Timeout());
        await TicksAsync(harness, 2);
        await RestartTaskAsync(harness);
        Assert.Null(harness.MountCallsStuckIssue);
        Assert.Equal(0, harness.Restarter.Calls);

        await TicksAsync(harness, 1);
        await RestartTaskAsync(harness);
        Assert.NotNull(harness.MountCallsStuckIssue);
    }

    [Fact]
    public async Task Failures_that_are_not_timeouts_never_raise_the_issue_however_long_they_last()
    {
        var harness = await TimingOutAsync();
        harness.Rclone.MakeListMountsThrow(new HttpRequestException("connection refused"));

        await TicksAsync(harness, 30);
        await RestartTaskAsync(harness);

        Assert.Null(harness.MountCallsStuckIssue);
        Assert.Equal(0, harness.Restarter.Calls);
    }

    [Fact]
    public async Task A_listmounts_that_answers_clears_the_issue_and_ends_the_episode()
    {
        var harness = await TimingOutAsync();
        await TicksAsync(harness, 3);
        await RestartTaskAsync(harness);
        Assert.NotNull(harness.MountCallsStuckIssue);

        harness.Rclone.StopThrowingFromListMounts();
        await TicksAsync(harness, 1);

        Assert.Null(harness.MountCallsStuckIssue);
        Assert.Contains(harness.Log.Entries, e => e.Message.Contains("rclone answers mount/listmounts again"));
    }

    // ------------------------------------------------------------------------------------------
    // One restart per episode; ten minutes shared with bs-7nc
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task It_is_one_restart_per_episode_however_long_the_timeouts_continue()
    {
        var harness = await TimingOutAsync();

        await TicksAsync(harness, 3);
        await RestartTaskAsync(harness);
        Assert.Equal(1, harness.Restarter.Calls);

        // Two hours more, past the ten-minute limit many times over: no loop.
        await TicksAsync(harness, 2 * 60 * 60 / TickSeconds);
        await RestartTaskAsync(harness);

        Assert.Equal(1, harness.Restarter.Calls);
        var issue = harness.MountCallsStuckIssue;
        Assert.NotNull(issue);
        Assert.Contains("will not ask again by itself", issue.Detail);
    }

    [Fact]
    public async Task A_failure_that_is_not_a_timeout_does_not_end_the_episode_so_the_restart_is_not_repeated()
    {
        var harness = await TimingOutAsync();
        await TicksAsync(harness, 3);
        await RestartTaskAsync(harness);

        // rcd refuses connections for a while (it is being restarted), then times out again.
        harness.Rclone.MakeListMountsThrow(new HttpRequestException("connection refused"));
        await TicksAsync(harness, 5);
        Assert.NotNull(harness.MountCallsStuckIssue); // only an answer clears it
        harness.Rclone.MakeListMountsThrow(Timeout());
        await TicksAsync(harness, 60 * 60 / TickSeconds);
        await RestartTaskAsync(harness);

        Assert.Equal(1, harness.Restarter.Calls);
    }

    [Fact]
    public async Task A_new_episode_after_the_limit_gets_its_own_restart_and_one_inside_it_does_not()
    {
        var harness = await TimingOutAsync();
        await TicksAsync(harness, 3);
        await RestartTaskAsync(harness);
        Assert.Equal(1, harness.Restarter.Calls);

        // It answers, then wedges again about two minutes after the first restart: a new episode, held back.
        harness.Rclone.StopThrowingFromListMounts();
        await TicksAsync(harness, 1);
        Assert.Null(harness.MountCallsStuckIssue);
        harness.Rclone.MakeListMountsThrow(Timeout());
        await TicksAsync(harness, 3);
        await RestartTaskAsync(harness);
        Assert.Equal(1, harness.Restarter.Calls);
        Assert.NotNull(harness.MountCallsStuckIssue);

        // Ten minutes after the first request the limit has lapsed and the episode is still running.
        await TicksAsync(harness, 10 * 60 / TickSeconds);
        await RestartTaskAsync(harness);
        Assert.Equal(2, harness.Restarter.Calls);
    }

    [Fact]
    public async Task A_restart_for_a_stuck_drain_holds_this_one_back_until_ten_minutes_have_passed()
    {
        var harness = Harness(HostFixtures.OnDemand("archive", drive: "Q:"));
        await harness.StartAsync();
        await harness.RunAsync(() => harness.Supervisor.RequestMountAsync("archive"));
        await StartStuckDrainAsync(harness, "archive", "Q:");
        for (var elapsed = 0; elapsed < 130; elapsed += 5)
        {
            await harness.AdvanceAsync(TimeSpan.FromSeconds(5));
        }

        await RestartTaskAsync(harness);
        Assert.Equal(1, harness.Restarter.Calls); // bs-7nc's, at 130 s
        Assert.NotNull(harness.StuckDrainIssue);

        // The restart cured the drive; then rcd's mount calls wedge: three timeouts, inside the ten minutes.
        harness.Rclone.SimulateMountLost("Q:");
        await harness.AdvanceAsync(TimeSpan.FromSeconds(5));
        harness.Rclone.MakeListMountsThrow(Timeout());
        await TicksAsync(harness, 4);
        await RestartTaskAsync(harness);

        Assert.Equal(1, harness.Restarter.Calls);
        var issue = harness.MountCallsStuckIssue;
        Assert.NotNull(issue);
        Assert.Contains("less than ten minutes ago", issue.Detail);
        Assert.Single(
            harness.Log.Entries,
            e => e.Message.Contains("not requesting another until")
                 && e.Message.Contains("mount calls are still stuck")); // once, not on every tick

        // Ten minutes after bs-7nc's request: requested, on the first timeout after the limit.
        await TicksAsync(harness, 10 * 60 / TickSeconds);
        await RestartTaskAsync(harness);
        Assert.Equal(2, harness.Restarter.Calls);
        Assert.DoesNotContain("less than ten minutes ago", harness.MountCallsStuckIssue!.Detail);
    }

    [Fact]
    public async Task A_restart_for_stuck_mount_calls_holds_back_a_stuck_drain_until_ten_minutes_have_passed()
    {
        var harness = Harness(HostFixtures.OnDemand("archive", drive: "Q:"));
        await harness.StartAsync();
        await harness.RunAsync(() => harness.Supervisor.RequestMountAsync("archive"));
        harness.Rclone.MakeListMountsThrow(Timeout());
        await TicksAsync(harness, 3);
        await RestartTaskAsync(harness);
        Assert.Equal(1, harness.Restarter.Calls); // this trigger's, 90 s in

        harness.Rclone.StopThrowingFromListMounts();
        await TicksAsync(harness, 1);
        Assert.Null(harness.MountCallsStuckIssue);

        // Now a drain sticks: 130 s later it is due its own restart, but one was requested 2 minutes ago.
        await StartStuckDrainAsync(harness, "archive", "Q:");
        for (var elapsed = 0; elapsed < 135; elapsed += 5)
        {
            await harness.AdvanceAsync(TimeSpan.FromSeconds(5));
        }

        await RestartTaskAsync(harness);
        Assert.Equal(1, harness.Restarter.Calls);
        var issue = harness.StuckDrainIssue;
        Assert.NotNull(issue);
        Assert.Contains("too recently", issue.Detail);

        // Ten minutes after the first request the drain, still stuck, gets its restart.
        for (var elapsed = 0; elapsed < 10 * 60; elapsed += 5)
        {
            await harness.AdvanceAsync(TimeSpan.FromSeconds(5));
        }

        await RestartTaskAsync(harness);
        Assert.Equal(2, harness.Restarter.Calls);
    }

    // ------------------------------------------------------------------------------------------
    // A stuck drain is bs-7nc's case, not this trigger's
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Timeouts_are_not_counted_while_a_host_is_draining_and_bs7ncs_restart_fires_at_its_own_time()
    {
        var harness = Harness(HostFixtures.OnDemand("archive", drive: "Q:"));
        await harness.StartAsync();
        await harness.RunAsync(() => harness.Supervisor.RequestMountAsync("archive"));
        harness.Rclone.MakeListMountsThrow(Timeout()); // the wedged lock: every mount call times out
        await StartStuckDrainAsync(harness, "archive", "Q:");

        // Four reconciliation ticks (120 s) with the host draining: more than 3 timeouts, nothing raised.
        // bs-7nc's limit (the forced unmount at 10 s, plus two minutes) has not come.
        await AdvanceSecondsAsync(harness, 120);
        await RestartTaskAsync(harness);
        Assert.Null(harness.MountCallsStuckIssue);
        Assert.Equal(0, harness.Restarter.Calls);
        Assert.Null(harness.StuckDrainIssue);

        // bs-7nc's restart fires at its own time (130 s after the drain started: forced unmount at 10 s plus
        // two minutes), is not held back, and the other issue still has not appeared.
        await AdvanceSecondsAsync(harness, 10);
        await RestartTaskAsync(harness);
        Assert.Equal(1, harness.Restarter.Calls);
        Assert.NotNull(harness.StuckDrainIssue);
        Assert.DoesNotContain("too recently", harness.StuckDrainIssue!.Detail);
        Assert.Null(harness.MountCallsStuckIssue);

        await AdvanceSecondsAsync(harness, 20 * TickSeconds);
        Assert.Null(harness.MountCallsStuckIssue);
        Assert.Equal(1, harness.Restarter.Calls);
    }

    [Fact]
    public async Task Once_the_drain_has_completed_three_more_timeouts_do_trigger()
    {
        var harness = Harness(HostFixtures.OnDemand("archive", drive: "Q:"));
        await harness.StartAsync();
        await harness.RunAsync(() => harness.Supervisor.RequestMountAsync("archive"));
        harness.Rclone.MakeListMountsThrow(Timeout());
        await StartStuckDrainAsync(harness, "archive", "Q:");
        await AdvanceSecondsAsync(harness, 3 * TickSeconds);
        Assert.Null(harness.MountCallsStuckIssue);

        // The drain completes once rclone can say the drive is gone.
        harness.Rclone.StopThrowingFromListMounts();
        harness.Rclone.SimulateMountLost("Q:");
        await harness.AdvanceAsync(TimeSpan.FromSeconds(5));
        Assert.NotEqual(MountState.Draining, harness.Snapshot("archive").State);

        // The count starts from nothing: two timeouts do nothing, the third triggers.
        harness.Rclone.MakeListMountsThrow(Timeout());
        await TicksAsync(harness, 2);
        await RestartTaskAsync(harness);
        Assert.Null(harness.MountCallsStuckIssue);
        Assert.Equal(0, harness.Restarter.Calls);

        await TicksAsync(harness, 1);
        await RestartTaskAsync(harness);
        Assert.NotNull(harness.MountCallsStuckIssue);
        Assert.Equal(1, harness.Restarter.Calls);
    }

    // ------------------------------------------------------------------------------------------
    // Suspend (I8), preemption, no restarter
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Nothing_is_raised_or_requested_while_suspended_and_the_resume_starts_the_count_again()
    {
        var harness = await TimingOutAsync();
        await TicksAsync(harness, 2);

        await harness.RunAsync(() => harness.Supervisor.SuspendAsync());
        await TicksAsync(harness, 10);
        await RestartTaskAsync(harness);
        Assert.Null(harness.MountCallsStuckIssue);
        Assert.Equal(0, harness.Restarter.Calls);

        // The resume's own reconciliation times out too: one, not a third. Without the reset it would be.
        await harness.RunAsync(() => harness.Supervisor.ResumeAsync());
        await RestartTaskAsync(harness);
        Assert.Null(harness.MountCallsStuckIssue);
        Assert.Equal(0, harness.Restarter.Calls);

        await TicksAsync(harness, 1);
        Assert.Null(harness.MountCallsStuckIssue);

        await TicksAsync(harness, 1); // the third since the resume
        await RestartTaskAsync(harness);
        Assert.NotNull(harness.MountCallsStuckIssue);
        Assert.Equal(1, harness.Restarter.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_timeout_that_a_pending_suspend_preempted_does_not_count(bool suspendArrives)
    {
        var config = HostFixtures.Build(HostFixtures.Global(), HostFixtures.OnDemand("archive", drive: "Q:"));
        var h = new PreemptionHarness(config);
        await h.StartAsync();
        h.RcloneFake.MakeListMountsThrow(Timeout());
        await h.AdvanceAsync(Tick);
        await h.AdvanceAsync(Tick); // two counted

        // The third tick's listmounts is in flight when it fails with a timeout.
        var held = h.Rclone.HoldNextListMounts(HoldMode.IgnoreToken);
        h.FireTimers(Tick);
        var pump = h.Pump();
        await held.Entered.WaitAsync(PreemptionHarness.Guard);
        Task? suspend = null;
        if (suspendArrives)
        {
            suspend = h.Supervisor.SuspendAsync(); // cancels the tick's preemption token
        }

        held.Release();
        await pump;
        await h.Pump();
        if (suspend is not null)
        {
            await suspend.WaitAsync(PreemptionHarness.Guard);
        }

        if (!suspendArrives)
        {
            await h.Restarter.Started; // the restart begins on the thread pool; wait for it rather than race it
        }

        var raised = h.Health.Current.Issues.Any(i => i.Code == HealthIssueCodes.MountCallsStuck);
        Assert.Equal(!suspendArrives, raised); // the control: the same third timeout, not preempted, raises it
        Assert.Equal(suspendArrives ? 0 : 1, h.Restarter.Calls);
    }

    [Fact]
    public async Task Without_a_restarter_the_issue_is_raised_says_so_and_the_warning_is_logged_once()
    {
        var harness = Harness(HostFixtures.OnDemand("archive", drive: "Q:"));
        harness.RestarterAvailable = false;
        await harness.StartAsync();
        harness.Rclone.MakeListMountsThrow(Timeout());

        await TicksAsync(harness, 10);

        Assert.Equal(0, harness.Restarter.Calls);
        var issue = harness.MountCallsStuckIssue;
        Assert.NotNull(issue);
        Assert.Contains("does not manage this rclone process", issue.Detail);
        Assert.Single(harness.Log.Entries, e => e.Message.Contains("not being managed by this process"));
    }

    // ------------------------------------------------------------------------------------------
    // How the restart runs, and what the issue says about it
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_restart_is_not_awaited_on_the_supervisor_channel()
    {
        var harness = await TimingOutAsync();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Restarter.Gate = gate;

        await TicksAsync(harness, 3);
        await harness.Restarter.Started; // begun on the thread pool, and held open by the gate
        Assert.False(RestartTaskAsync(harness).IsCompleted);

        // OnRcloneRestartedAsync waits for the channel: it could never run if the restart were awaited there.
        harness.Rclone.StopThrowingFromListMounts();
        await harness.RunAsync(() => harness.Supervisor.OnRcloneRestartedAsync());
        Assert.Null(harness.MountCallsStuckIssue);

        gate.SetResult(true);
        await RestartTaskAsync(harness);
        Assert.Equal(1, harness.Restarter.Calls);
        Assert.Null(harness.MountCallsStuckIssue); // an outcome arriving after the episode ended raises nothing
    }

    [Fact]
    public async Task The_issue_says_a_restart_was_requested_until_it_finished_and_then_what_happened()
    {
        var harness = await TimingOutAsync();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Restarter.Gate = gate;
        await TicksAsync(harness, 3);
        await harness.Restarter.Started;
        await harness.Supervisor.DrainAsync();

        var pending = harness.MountCallsStuckIssue!.Detail;
        Assert.Contains("has asked rclone to restart", pending);
        Assert.DoesNotContain("came back healthy", pending);
        Assert.DoesNotContain("did not report healthy", pending);

        gate.SetResult(false);
        await RestartTaskAsync(harness);
        await harness.Supervisor.DrainAsync();
        var notHealthy = harness.MountCallsStuckIssue!.Detail;
        Assert.Contains("did not report healthy", notHealthy);
        Assert.DoesNotContain("came back healthy", notHealthy);
    }

    [Fact]
    public async Task The_issue_says_rclone_came_back_healthy_only_when_the_restart_reported_it()
    {
        var harness = await TimingOutAsync();
        await TicksAsync(harness, 3);
        await RestartTaskAsync(harness);
        await harness.Supervisor.DrainAsync();

        Assert.Contains("rclone came back healthy", harness.MountCallsStuckIssue!.Detail);
    }

    [Fact]
    public async Task A_restart_that_throws_is_logged_and_the_issue_gives_the_reason_without_a_second_attempt()
    {
        var harness = await TimingOutAsync();
        harness.Restarter.Throws = new InvalidOperationException("restart exploded");

        await TicksAsync(harness, 3);
        await RestartTaskAsync(harness);
        await harness.Supervisor.DrainAsync();

        Assert.Contains(
            harness.Log.Entries,
            e => e.Level == LogLevel.Error && e.Exception?.Message == "restart exploded");
        Assert.Contains("the restart failed (restart exploded)", harness.MountCallsStuckIssue!.Detail);

        await TicksAsync(harness, 30 * 60 / TickSeconds);
        Assert.Equal(1, harness.Restarter.Calls);
    }

    [Fact]
    public async Task The_other_triggers_outcome_never_appears_in_this_issue_and_this_ones_never_in_the_drains()
    {
        var harness = Harness(HostFixtures.OnDemand("archive", drive: "Q:"));
        harness.Restarter.Throws = new InvalidOperationException("restart exploded");
        await harness.StartAsync();
        await harness.RunAsync(() => harness.Supervisor.RequestMountAsync("archive"));
        harness.Rclone.MakeListMountsThrow(Timeout());
        await TicksAsync(harness, 3);
        await RestartTaskAsync(harness);
        await harness.Supervisor.DrainAsync();
        Assert.Contains("the restart failed", harness.MountCallsStuckIssue!.Detail);

        // The episode is still running (nothing has answered) when a drain begins; it counts nothing, and
        // bs-7nc's restart for it comes ten minutes after the first and succeeds.
        harness.Restarter.Throws = null;
        await StartStuckDrainAsync(harness, "archive", "Q:");
        await AdvanceSecondsAsync(harness, 11 * 60 + 60);
        await RestartTaskAsync(harness);
        await harness.Supervisor.DrainAsync();

        Assert.Equal(2, harness.Restarter.Calls);
        Assert.Contains("rclone came back healthy", harness.StuckDrainIssue!.Detail);
        Assert.Contains("the restart failed", harness.MountCallsStuckIssue!.Detail);
        Assert.DoesNotContain("the restart failed", harness.StuckDrainIssue!.Detail);
    }

    [Fact]
    public async Task Mounts_dropped_by_the_automatic_restart_are_a_repair_and_the_answer_afterwards_clears_the_issue()
    {
        var harness = await TimingOutAsync(HostFixtures.Persistent("prod", drive: "P:"));
        Assert.Equal(MountState.Mounted, harness.Snapshot("prod").State);

        await TicksAsync(harness, 3);
        await RestartTaskAsync(harness);
        Assert.Equal(1, harness.Restarter.Calls);
        Assert.NotNull(harness.MountCallsStuckIssue);

        // The fresh rcd knows no mounts; the orchestrator then reports it healthy.
        harness.Rclone.StopThrowingFromListMounts();
        harness.Rclone.SimulateMountLost("P:");
        await harness.RunAsync(() => harness.Supervisor.OnRcloneRestartedAsync());

        var drain = Assert.Single(
            harness.Supervisor.GetTransitionHistory(),
            e => e.HostKey == "prod" && e.To == MountState.Draining);
        Assert.Equal(DrainCause.Repair, drain.DrainCause);
        Assert.Null(harness.MountCallsStuckIssue);
    }

    [Fact]
    public async Task The_issue_changes_no_host_state_and_leaves_a_mounted_host_mounted()
    {
        var harness = await TimingOutAsync(HostFixtures.Persistent("prod", drive: "P:"));
        var before = harness.Supervisor.GetTransitionHistory().Count;

        await TicksAsync(harness, 10);
        await RestartTaskAsync(harness);

        Assert.NotNull(harness.MountCallsStuckIssue);
        Assert.Equal(MountState.Mounted, harness.Snapshot("prod").State);
        Assert.Equal(before, harness.Supervisor.GetTransitionHistory().Count);
    }

    // ------------------------------------------------------------------------------------------
    // The banner
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void The_banner_leads_with_Restart_rclone_for_the_new_code()
    {
        Assert.Equal(
            [RepairActionKind.RestartRclone, RepairActionKind.UnmountAllAndReprobe, RepairActionKind.RestartBosun],
            RepairActionPlan.ForIssue(HealthIssueCodes.MountCallsStuck));
    }
}
