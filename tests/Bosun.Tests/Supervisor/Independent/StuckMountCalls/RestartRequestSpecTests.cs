using Bosun.Health;
using Bosun.Repair;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;
using Microsoft.Extensions.Logging;

namespace Bosun.Tests.Supervisor.Independent.StuckMountCalls;

/// <summary>
/// bs-92d: how the restart is requested and reported. It is fired off the channel and never awaited
/// there; its outcome (requested, healthy, not healthy, failed) rewords the issue, which never claims more
/// than has happened; an outcome that arrives after its episode is over does not touch a later issue;
/// with no restarter the issue is raised alone and the log says so once; the banner leads with Restart
/// rclone; the restart is Bosun's own, so the mounts it drops are a repair, and nothing remounts without a
/// fresh probe.
/// </summary>
/// <remarks>
/// Written from the spec by the test author, independently of the implementer's tests. The spec does not
/// fix the wording, so wording tests compare the issue's detail between outcomes rather than match text.
/// </remarks>
public sealed class RestartRequestSpecTests
{
    private static StuckMountCallsRig OnDemandOnly() => new(HostFixtures.OnDemand("od", drive: "Q:"));

    /// <summary>Bug caught: the restart awaited inside the channel step (the production restart ends in
    /// <c>OnRcloneRestartedAsync</c>, which waits for the channel: a deadlock), so the tick never finishes,
    /// later ticks never run and commands hang while the restart is in progress.</summary>
    [Fact]
    public async Task The_restart_is_not_awaited_on_the_channel()
    {
        var rig = OnDemandOnly();
        await rig.StartAsync();
        var gate = rig.Restarter.HoldNextCall();

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(3);   // PumpAsync's bounded drain fails here if the step awaits the restart
        rig.AssertRequests(1, "threshold");
        Assert.False(gate.Task.IsCompleted);

        // Later ticks still run and a command still completes, all while the restart is held open.
        var callsBefore = rig.Rclone.ListMountsLog.Count;
        await rig.StepToTickAsync(5);
        Assert.True(rig.Rclone.ListMountsLog.Count >= callsBefore + 2, "reconciliation ticks stopped during the restart");

        var command = rig.Supervisor.RequestMountAsync("od");
        await rig.PumpAsync();
        var finished = await Task.WhenAny(command, Task.Delay(StuckMountCallsRig.Guard));
        Assert.True(finished == command, "a command did not complete while the restart was in progress");
        Assert.False(gate.Task.IsCompleted);

        gate.SetResult(true);
        await rig.SettleRestartAsync();
        rig.AssertRequests(1, "one restart");
    }

    /// <summary>Bug caught: the issue claiming the restart is done (or failed) before its outcome is known;
    /// one wording for every outcome (so a failed or unhealthy restart reads as a successful one); or the
    /// outcome clearing the issue (only a listmounts answer clears it).</summary>
    [Fact]
    public async Task The_issue_says_requested_until_the_outcome_and_each_outcome_reads_differently()
    {
        var requested = await RequestedDetailAsync(release: null);
        var healthy = await RequestedDetailAsync(release: g => g.SetResult(true));
        var notHealthy = await RequestedDetailAsync(release: g => g.SetResult(false));
        var failed = await RequestedDetailAsync(release: g => g.SetException(new InvalidOperationException("the port is held by another process")));

        var all = new[] { ("requested", requested), ("healthy", healthy), ("not healthy", notHealthy), ("failed", failed) };
        var report = string.Join(Environment.NewLine, all.Select(a => $"  {a.Item1}: {a.Item2}"));
        Assert.True(all.Select(a => a.Item2).Distinct().Count() == 4, "two outcomes read the same:" + Environment.NewLine + report);
    }

    /// <summary>Runs to the threshold with the restart held, optionally releases it, and returns the issue's
    /// detail (also asserting the issue is still raised and Degraded).</summary>
    private static async Task<string> RequestedDetailAsync(Action<TaskCompletionSource<bool>>? release)
    {
        var rig = OnDemandOnly();
        await rig.StartAsync();
        var gate = rig.Restarter.HoldNextCall();
        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(3);
        rig.AssertRequests(1, "threshold");
        var atRequest = rig.Issue!.Detail;

        if (release is null)
        {
            // Still requested a tick later: nothing has happened to the restart yet.
            await rig.StepToTickAsync(4);
            Assert.Equal(atRequest, rig.Issue!.Detail);
            return atRequest;
        }

        release(gate);
        await rig.SettleRestartAsync();
        Assert.NotNull(rig.Issue);
        Assert.Equal(HealthLevel.Degraded, rig.Issue.Severity);
        Assert.True(atRequest != rig.Issue.Detail, "the outcome did not reword the issue:" + Environment.NewLine + rig.IssueHistory());
        return rig.Issue.Detail;
    }

    /// <summary>Bug caught: a late outcome re-raising an issue that a listmounts answer already cleared.</summary>
    [Fact]
    public async Task An_outcome_arriving_after_the_episode_ended_does_not_raise_the_issue_again()
    {
        var rig = OnDemandOnly();
        await rig.StartAsync();
        var gate = rig.Restarter.HoldNextCall();

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(3);
        rig.Rclone.Mode = ListMountsMode.Answer;
        await rig.StepToTickAsync(4);
        Assert.Null(rig.Issue);

        gate.SetResult(true);
        await rig.SettleRestartAsync();
        await rig.StepToTickAsync(6);
        Assert.True(rig.Issue is null, "a late restart outcome raised the issue again:" + Environment.NewLine + rig.IssueHistory());
    }

    /// <summary>Bug caught: the previous episode's restart outcome rewording the NEXT episode's issue, so an
    /// issue whose own restart is held back by the ten-minute limit says the restart happened (the spec:
    /// each issue keeps its own record of its own restart; the one held back says why); or the held-back
    /// restart then never requested.</summary>
    [Fact]
    public async Task An_outcome_arriving_after_a_new_episode_began_does_not_reword_the_new_issue()
    {
        var rig = OnDemandOnly();
        await rig.StartAsync();
        var gate = rig.Restarter.HoldNextCall();

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(3);                    // episode 1, restart requested and held open
        rig.Rclone.Mode = ListMountsMode.Answer;
        await rig.StepToTickAsync(4);                    // episode 1 over
        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(7);                    // episode 2, its restart held back by the limit
        rig.AssertRequests(1, "episode 2 inside ten minutes");
        var heldBack = rig.Issue!.Detail;

        gate.SetResult(true);                            // episode 1's restart finishes now
        await rig.SettleRestartAsync();
        await rig.StepToTickAsync(8);
        Assert.True(rig.Issue is not null && rig.Issue.Detail == heldBack,
            "episode 1's restart outcome reworded episode 2's held-back issue:" + Environment.NewLine + rig.IssueHistory());

        await rig.StepToTickAsync(24);
        rig.AssertRequests(2, "episode 2's own restart once the limit lapsed");
    }

    /// <summary>Bug caught: with no restarter (rclone not managed by this process) the issue not raised, the
    /// supervisor throwing, or the "cannot restart" log line repeated every tick (the spec: said once); or
    /// the issue claiming a restart was requested.</summary>
    [Fact]
    public async Task With_no_restarter_the_issue_is_raised_and_the_log_says_so_once()
    {
        var requestedDetail = await RequestedDetailAsync(release: null);

        var rig = OnDemandOnly();
        rig.RestarterAvailable = false;
        await rig.StartAsync();
        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(2);
        var before = rig.Log.Entries.Count;

        await rig.StepToTickAsync(3);
        Assert.NotNull(rig.Issue);
        Assert.Equal(HealthLevel.Degraded, rig.Issue.Severity);
        rig.AssertRequests(0, "no restarter");
        Assert.NotEqual(requestedDetail, rig.Issue.Detail);

        static bool AboutRestart(CapturingLogger<MountSupervisor>.LogEntry e) =>
            e.Level >= LogLevel.Information && e.Message.Contains("restart", StringComparison.OrdinalIgnoreCase);
        var saidAtThreshold = rig.Log.Entries.Skip(before).Count(AboutRestart);
        Assert.True(saidAtThreshold >= 1, "nothing in the log says rclone could not be restarted");

        await rig.StepToTickAsync(30);
        var saidInTotal = rig.Log.Entries.Skip(before).Count(AboutRestart);
        Assert.True(saidInTotal == saidAtThreshold,
            $"the restart-related log line was repeated: {saidAtThreshold} at the threshold, {saidInTotal} after 27 more timeouts:" +
            Environment.NewLine + string.Join(Environment.NewLine, rig.Log.Entries.Skip(before).Where(AboutRestart).Select(e => "  " + e.Message)));
        Assert.NotNull(rig.Issue);
    }

    /// <summary>Bug caught: the new code not getting Restart rclone first in the banner (the spec relies on
    /// the <c>rclone.</c> prefix and <c>RepairActionPlan</c>).</summary>
    [Fact]
    public async Task The_banner_leads_with_restart_rclone()
    {
        Assert.Equal(RepairActionKind.RestartRclone, RepairActionPlan.ForIssue("rclone.mount-calls-stuck")[0]);

        var rig = OnDemandOnly();
        await rig.StartAsync();
        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(3);
        var top = rig.HealthService.Current.Issues[0];
        Assert.Equal(HealthIssueCodes.MountCallsStuck, top.Code);
        Assert.Equal(RepairActionKind.RestartRclone, RepairActionPlan.ForIssue(top.Code)[0]);
    }

    /// <summary>Bug caught: the restart not marked as Bosun's own, so the drives it drops are recorded as an
    /// unexpected unmount (<c>DrainCause.Automatic</c>, which toasts); a dropped persistent drive remounted
    /// without passing a fresh probe (I1); or the issue not cleared by the post-restart reconciliation's
    /// answer.</summary>
    [Fact]
    public async Task After_the_restart_dropped_drives_are_a_repair_and_remount_only_after_a_fresh_probe()
    {
        var rig = new StuckMountCallsRig(HostFixtures.Persistent("alpha", drive: "P:"));
        await rig.StartAsync();
        Assert.Equal(MountState.Mounted, rig.State("alpha"));
        var historyBefore = rig.Supervisor.GetTransitionHistory().Count;

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(3);
        rig.AssertRequests(1, "threshold");
        Assert.Equal(MountState.Mounted, rig.State("alpha"));

        // The restart finished (the rig's restarter reported healthy); the new rcd has no mounts and answers.
        rig.Inner.SimulateMountLost("P:");
        rig.Rclone.Mode = ListMountsMode.Answer;
        await rig.StepAsync(TimeSpan.FromSeconds(5));
        await rig.RunAsync(() => rig.Supervisor.OnRcloneRestartedAsync());
        Assert.Null(rig.Issue);

        Assert.True(await rig.StepUntilAsync(() => rig.State("alpha") == MountState.Mounted
            && rig.Supervisor.GetTransitionHistory().Count > historyBefore + 2, TimeSpan.FromMinutes(2)),
            "the persistent host did not come back");

        var drains = rig.Supervisor.GetTransitionHistory()
            .Where(e => e.HostKey == "alpha" && e.To == MountState.Draining)
            .ToList();
        Assert.Single(drains);
        Assert.Equal(DrainCause.Repair, drains[0].DrainCause);

        rig.AssertNothingReachedMountingExceptFromReady();
        rig.AssertNoGuardViolations();
        rig.AssertRequests(1, "one restart");
    }
}
