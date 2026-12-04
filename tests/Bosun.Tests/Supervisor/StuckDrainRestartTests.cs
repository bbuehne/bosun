using Bosun.Configuration;
using Bosun.Health;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;
using Microsoft.Extensions.Logging;

namespace Bosun.Tests.Supervisor;

/// <summary>
/// bs-7nc (maintainer decision A, ADR-020's amendment): a drain whose unmount never confirms is escalated
/// once to a forced unmount; if it is STILL unconfirmed two minutes later Bosun asks for ONE rclone restart
/// and raises <see cref="HealthIssueCodes.MountDrainStuck"/>. The restart runs off the supervisor channel, is
/// limited to one per drain episode and one per ten minutes, never starts around a suspend (I8), and never
/// completes a drain: <c>Draining -&gt; Disabled</c> still waits for <c>mount/listmounts</c> (rule 4).
/// Timeline of the helper's host: unmount requested at t=0, forced unmount at t=10, stuck limit at t=130.
/// </summary>
public sealed class StuckDrainRestartTests
{
    private const int StuckAtSeconds = 130;

    private static SupervisorHarness Harness(params HostConfig[] hosts) =>
        new(HostFixtures.Build(HostFixtures.Global(), hosts));

    /// <summary>Mounts the on-demand host, makes its unmount never confirm, and starts the user's unmount.</summary>
    private static async Task StartStuckDrainAsync(SupervisorHarness harness, string key, string drive)
    {
        await harness.RunAsync(() => harness.Supervisor.RequestMountAsync(key));
        Assert.Equal(MountState.Mounted, harness.Snapshot(key).State);
        harness.Rclone.ConfirmUnmountAfterCall(drive, int.MaxValue);
        await harness.RunAsync(() => harness.Supervisor.RequestUnmountAsync(key));
        Assert.Equal(MountState.Draining, harness.Snapshot(key).State);
    }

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

    [Fact]
    public async Task A_drain_still_unconfirmed_two_minutes_after_its_forced_unmount_requests_one_restart_and_raises_the_issue()
    {
        var harness = Harness(HostFixtures.OnDemand("archive", drive: "Q:"));
        await harness.StartAsync();
        await StartStuckDrainAsync(harness, "archive", "Q:");

        await AdvanceSecondsAsync(harness, StuckAtSeconds - 5);
        await RestartTaskAsync(harness);
        Assert.Equal(0, harness.Restarter.Calls);
        Assert.Null(harness.StuckDrainIssue);

        await AdvanceSecondsAsync(harness, 5);
        await RestartTaskAsync(harness);

        Assert.Equal(1, harness.Restarter.Calls);
        var issue = harness.StuckDrainIssue;
        Assert.NotNull(issue);
        Assert.Equal(HealthLevel.Degraded, issue.Severity);
        Assert.Contains("Q:", issue.Detail);
        Assert.Contains("archive", issue.Detail);

        // Asking for a restart is not a confirmation: the drive is still listed, so the host is still draining (rule 4).
        Assert.Equal(MountState.Draining, harness.Snapshot("archive").State);
    }

    [Fact]
    public async Task The_request_is_one_warning_naming_the_host_and_how_long_the_drain_has_been_stuck()
    {
        var harness = Harness(HostFixtures.OnDemand("archive", drive: "Q:"));
        await harness.StartAsync();
        await StartStuckDrainAsync(harness, "archive", "Q:");

        await AdvanceSecondsAsync(harness, StuckAtSeconds + 600);
        await RestartTaskAsync(harness);

        var requested = harness.Log.Entries
            .Where(e => e.Message.Contains("requesting ONE automatic rclone restart"))
            .ToList();
        var entry = Assert.Single(requested);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("archive", entry.Message);
        Assert.Contains("Q:", entry.Message);
        Assert.Contains("00:02:10", entry.Message); // the drain has been going 130 s
    }

    [Fact]
    public async Task A_drain_that_confirms_before_the_limit_never_asks_for_a_restart()
    {
        var harness = Harness(HostFixtures.OnDemand("archive", drive: "Q:"));
        await harness.StartAsync();
        await StartStuckDrainAsync(harness, "archive", "Q:");
        await AdvanceSecondsAsync(harness, 60);

        harness.Rclone.SimulateMountLost("Q:");
        await AdvanceSecondsAsync(harness, 5);
        Assert.NotEqual(MountState.Draining, harness.Snapshot("archive").State);

        await AdvanceSecondsAsync(harness, 600);
        await RestartTaskAsync(harness);
        Assert.Equal(0, harness.Restarter.Calls);
        Assert.Null(harness.StuckDrainIssue);
    }

    [Fact]
    public async Task It_is_one_restart_per_drain_episode_however_long_the_drain_stays_stuck()
    {
        var harness = Harness(HostFixtures.OnDemand("archive", drive: "Q:"));
        await harness.StartAsync();
        await StartStuckDrainAsync(harness, "archive", "Q:");

        await AdvanceSecondsAsync(harness, StuckAtSeconds);
        await RestartTaskAsync(harness);
        Assert.Equal(1, harness.Restarter.Calls);

        // Two hours more, past the ten-minute rate limit many times over: no loop.
        await AdvanceSecondsAsync(harness, 2 * 60 * 60);
        await RestartTaskAsync(harness);

        Assert.Equal(1, harness.Restarter.Calls);
        Assert.Equal(MountState.Draining, harness.Snapshot("archive").State);
        Assert.NotNull(harness.StuckDrainIssue); // it stays, and the 5 s retries continue
        Assert.True(harness.Rclone.UnmountCallCountFor("Q:") > 100);
    }

    [Fact]
    public async Task The_issue_clears_when_the_drive_is_finally_confirmed_gone_and_the_host_leaves_Draining()
    {
        var harness = Harness(HostFixtures.OnDemand("archive", drive: "Q:"));
        await harness.StartAsync();
        await StartStuckDrainAsync(harness, "archive", "Q:");
        await AdvanceSecondsAsync(harness, StuckAtSeconds);
        await RestartTaskAsync(harness);
        Assert.NotNull(harness.StuckDrainIssue);

        // What a fresh rcd's listmounts looks like.
        harness.Rclone.SimulateMountLost("Q:");
        await AdvanceSecondsAsync(harness, 5);

        Assert.NotEqual(MountState.Draining, harness.Snapshot("archive").State);
        Assert.Null(harness.StuckDrainIssue);
    }

    [Fact]
    public async Task The_restart_is_not_awaited_on_the_supervisor_channel()
    {
        // OnRcloneRestartedAsync (what a finished restart triggers) waits for the channel. If the supervisor
        // awaited the restart inside a channel step, that call could never run: a deadlock. Hold the restart
        // open and show the channel still serves commands and the drain keeps retrying.
        var harness = Harness(HostFixtures.OnDemand("archive", drive: "Q:"));
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Restarter.Gate = gate;
        await harness.StartAsync();
        await StartStuckDrainAsync(harness, "archive", "Q:");

        await AdvanceSecondsAsync(harness, StuckAtSeconds);
        await harness.Restarter.Started; // begun on the thread pool, and held open by the gate
        Assert.Equal(1, harness.Restarter.Calls);
        Assert.False(RestartTaskAsync(harness).IsCompleted); // still "restarting"

        var callsBefore = harness.Rclone.UnmountCallCountFor("Q:");
        await harness.RunAsync(() => harness.Supervisor.OnRcloneRestartedAsync());
        await AdvanceSecondsAsync(harness, 5);
        Assert.True(harness.Rclone.UnmountCallCountFor("Q:") > callsBefore);

        gate.SetResult(true);
        await RestartTaskAsync(harness);
        Assert.Equal(1, harness.Restarter.Calls);
    }

    [Fact]
    public async Task A_restart_that_throws_is_observed_logged_and_changes_nothing_else()
    {
        var harness = Harness(HostFixtures.OnDemand("archive", drive: "Q:"));
        harness.Restarter.Throws = new InvalidOperationException("restart exploded");
        await harness.StartAsync();
        await StartStuckDrainAsync(harness, "archive", "Q:");

        await AdvanceSecondsAsync(harness, StuckAtSeconds);
        await RestartTaskAsync(harness); // completes normally: the exception was caught inside the task

        Assert.Equal(1, harness.Restarter.Calls);
        Assert.Contains(
            harness.Log.Entries,
            e => e.Level == LogLevel.Error && e.Exception?.Message == "restart exploded");
        Assert.Equal(MountState.Draining, harness.Snapshot("archive").State);
        Assert.NotNull(harness.StuckDrainIssue);

        // It does not try again for this drain.
        await AdvanceSecondsAsync(harness, 30 * 60);
        Assert.Equal(1, harness.Restarter.Calls);
    }

    [Fact]
    public async Task The_issue_says_a_restart_was_requested_until_it_has_finished_and_never_claims_one_that_did_not_complete()
    {
        // Pending: requested, outcome unknown.
        var harness = Harness(HostFixtures.OnDemand("archive", drive: "Q:"));
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Restarter.Gate = gate;
        await harness.StartAsync();
        await StartStuckDrainAsync(harness, "archive", "Q:");
        await AdvanceSecondsAsync(harness, StuckAtSeconds);
        await harness.Restarter.Started;
        await harness.Supervisor.DrainAsync();
        var pending = harness.StuckDrainIssue!.Detail;
        Assert.Contains("asked rclone to restart", pending);
        Assert.DoesNotContain("restarted rclone", pending);
        Assert.DoesNotContain("came back healthy", pending);

        // Finished, not healthy: says so, and still does not say it restarted.
        gate.SetResult(false);
        await RestartTaskAsync(harness);
        await harness.Supervisor.DrainAsync();
        var notHealthy = harness.StuckDrainIssue!.Detail;
        Assert.Contains("asked rclone to restart once", notHealthy);
        Assert.Contains("did not report healthy", notHealthy);
        Assert.DoesNotContain("came back healthy", notHealthy);
        Assert.DoesNotContain("restarted rclone", notHealthy);
    }

    [Fact]
    public async Task The_issue_says_so_when_the_restart_failed_and_gives_the_reason()
    {
        var harness = Harness(HostFixtures.OnDemand("archive", drive: "Q:"));
        harness.Restarter.Throws = new InvalidOperationException("restart exploded");
        await harness.StartAsync();
        await StartStuckDrainAsync(harness, "archive", "Q:");
        await AdvanceSecondsAsync(harness, StuckAtSeconds);
        await RestartTaskAsync(harness);
        await harness.Supervisor.DrainAsync();

        var detail = harness.StuckDrainIssue!.Detail;
        Assert.Contains("asked rclone to restart once", detail);
        Assert.Contains("the restart failed (restart exploded)", detail);
        Assert.DoesNotContain("restarted rclone", detail);
        Assert.DoesNotContain("came back healthy", detail);
    }

    [Fact]
    public async Task The_issue_says_rclone_came_back_healthy_only_when_the_restart_reported_it()
    {
        var harness = Harness(HostFixtures.OnDemand("archive", drive: "Q:"));
        await harness.StartAsync();
        await StartStuckDrainAsync(harness, "archive", "Q:");
        await AdvanceSecondsAsync(harness, StuckAtSeconds);
        await RestartTaskAsync(harness);
        await harness.Supervisor.DrainAsync();

        Assert.Contains("rclone came back healthy", harness.StuckDrainIssue!.Detail);
    }

    [Fact]
    public async Task Two_hosts_stuck_at_once_share_one_restart_and_both_are_named()
    {
        var harness = Harness(
            HostFixtures.OnDemand("archive", drive: "Q:"),
            HostFixtures.OnDemand("media", drive: "R:"));
        await harness.StartAsync();
        await harness.RunAsync(() => harness.Supervisor.RequestMountAsync("archive"));
        await harness.RunAsync(() => harness.Supervisor.RequestMountAsync("media"));
        harness.Rclone.ConfirmUnmountAfterCall("Q:", int.MaxValue);
        harness.Rclone.ConfirmUnmountAfterCall("R:", int.MaxValue);
        await harness.RunAsync(() => harness.Supervisor.RequestUnmountAsync("archive"));
        await AdvanceSecondsAsync(harness, 30); // media starts draining 30 s later, so it passes the limit later
        await harness.RunAsync(() => harness.Supervisor.RequestUnmountAsync("media"));

        await AdvanceSecondsAsync(harness, StuckAtSeconds - 30 + 5);
        await RestartTaskAsync(harness);
        Assert.Equal(1, harness.Restarter.Calls); // archive is stuck; media is not yet

        // Media reaches its own limit later in the same episode: it was served by the one restart.
        await AdvanceSecondsAsync(harness, 60);
        await AdvanceSecondsAsync(harness, 30 * 60);
        await RestartTaskAsync(harness);

        Assert.Equal(1, harness.Restarter.Calls);
        var issue = harness.StuckDrainIssue;
        Assert.NotNull(issue);
        Assert.Contains("Q:", issue.Detail);
        Assert.Contains("R:", issue.Detail);
    }

    [Fact]
    public async Task A_later_episode_inside_ten_minutes_is_held_back_and_gets_its_restart_when_the_limit_lapses()
    {
        var harness = Harness(
            HostFixtures.OnDemand("archive", drive: "Q:"),
            HostFixtures.OnDemand("media", drive: "R:"));
        await harness.StartAsync();
        await StartStuckDrainAsync(harness, "archive", "Q:");
        await AdvanceSecondsAsync(harness, StuckAtSeconds);
        await RestartTaskAsync(harness);
        Assert.Equal(1, harness.Restarter.Calls);

        // The restart cured archive; media then gets stuck too, a new episode.
        harness.Rclone.SimulateMountLost("Q:");
        await AdvanceSecondsAsync(harness, 5);
        Assert.Null(harness.StuckDrainIssue);
        await StartStuckDrainAsync(harness, "media", "R:");

        // Stuck 130 s later, but only about 140 s after the first restart: held back, issue shown.
        await AdvanceSecondsAsync(harness, StuckAtSeconds + 5);
        await RestartTaskAsync(harness);
        Assert.Equal(1, harness.Restarter.Calls);
        var issue = harness.StuckDrainIssue;
        Assert.NotNull(issue);
        Assert.Contains("R:", issue.Detail);
        Assert.Contains("too recently", issue.Detail);
        Assert.Single(
            harness.Log.Entries,
            e => e.Message.Contains("not requesting another until")); // once, not on every 5 s retry

        // Ten minutes after the first request the limit has lapsed and the drain is still stuck.
        await AdvanceSecondsAsync(harness, 10 * 60);
        await RestartTaskAsync(harness);
        Assert.Equal(2, harness.Restarter.Calls);
    }

    [Fact]
    public async Task No_restart_is_requested_while_a_suspend_is_in_force_and_the_clock_restarts_at_the_resume()
    {
        var harness = Harness(HostFixtures.OnDemand("archive", drive: "Q:"));
        await harness.StartAsync();
        await StartStuckDrainAsync(harness, "archive", "Q:");
        await AdvanceSecondsAsync(harness, 60);

        await harness.RunAsync(() => harness.Supervisor.SuspendAsync());

        // Well past the limit counted from the forced unmount, with the machine suspended.
        await AdvanceSecondsAsync(harness, 300);
        await RestartTaskAsync(harness);
        Assert.Equal(0, harness.Restarter.Calls);
        Assert.Null(harness.StuckDrainIssue);

        await harness.RunAsync(() => harness.Supervisor.ResumeAsync());

        // The sleep is not stuck time: the limit counts from the resume.
        await AdvanceSecondsAsync(harness, StuckAtSeconds - 15);
        await RestartTaskAsync(harness);
        Assert.Equal(0, harness.Restarter.Calls);

        await AdvanceSecondsAsync(harness, 15);
        await RestartTaskAsync(harness);
        Assert.Equal(1, harness.Restarter.Calls);
    }

    [Fact]
    public async Task Without_a_restarter_the_issue_is_raised_and_says_so_and_nothing_throws()
    {
        var harness = Harness(HostFixtures.OnDemand("archive", drive: "Q:"));
        harness.RestarterAvailable = false;
        await harness.StartAsync();
        await StartStuckDrainAsync(harness, "archive", "Q:");

        await AdvanceSecondsAsync(harness, StuckAtSeconds + 60);

        Assert.Equal(0, harness.Restarter.Calls);
        var issue = harness.StuckDrainIssue;
        Assert.NotNull(issue);
        Assert.Contains("could not restart rclone by itself", issue.Detail);
        Assert.Equal(MountState.Draining, harness.Snapshot("archive").State);
    }

    [Fact]
    public async Task Mounts_dropped_by_the_automatic_restart_are_a_repair_not_an_unexpected_unmount()
    {
        var harness = Harness(
            HostFixtures.OnDemand("archive", drive: "Q:"),
            HostFixtures.Persistent("prod", drive: "P:"));
        await harness.StartAsync();
        Assert.Equal(MountState.Mounted, harness.Snapshot("prod").State);
        await StartStuckDrainAsync(harness, "archive", "Q:");
        await AdvanceSecondsAsync(harness, StuckAtSeconds);
        await RestartTaskAsync(harness);
        Assert.Equal(1, harness.Restarter.Calls);

        // The fresh rcd knows no mounts; the orchestrator then reports it healthy.
        harness.Rclone.SimulateMountLost("P:");
        harness.Rclone.SimulateMountLost("Q:");
        await harness.RunAsync(() => harness.Supervisor.OnRcloneRestartedAsync());

        var drain = Assert.Single(
            harness.Supervisor.GetTransitionHistory(),
            e => e.HostKey == "prod" && e.To == MountState.Draining);
        Assert.Equal(DrainCause.Repair, drain.DrainCause);
    }
}
