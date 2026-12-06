using Bosun.Health;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor.Independent.StuckMountCalls;

/// <summary>
/// bs-92d (ADR-020's second amendment; ARCHITECTURE §4 rule 4, Reconciliation, §6): the trigger is 3
/// consecutive reconciliation <c>mount/listmounts</c> timeouts; a non-timeout failure resets the run but
/// does not end the episode or clear the issue; only an answer ends the episode and clears the
/// Degraded <c>rclone.mount-calls-stuck</c> issue; one restart per episode; the startup call does not count;
/// the trigger itself changes no host state.
/// </summary>
/// <remarks>Written from the spec by the test author, independently of the implementer's tests.</remarks>
public sealed class ThresholdAndEpisodeSpecTests
{
    private static StuckMountCallsRig OnDemandOnly() => new(HostFixtures.OnDemand("od", drive: "Q:"));

    /// <summary>Bug caught: an off-by-one threshold (restart at 2 or 4 timeouts), no restart at all, the
    /// issue raised early, or the wrong severity (Faulted, which is for "cannot do its core job").</summary>
    [Fact]
    public async Task Two_timeouts_do_nothing_and_the_third_raises_the_issue_and_requests_exactly_one_restart()
    {
        var rig = OnDemandOnly();
        await rig.StartAsync();
        rig.Rclone.Mode = ListMountsMode.Timeout;

        await rig.StepToTickAsync(2);
        rig.AssertRequests(0, "after two consecutive timeouts");
        Assert.False(rig.IssueEverReported, "the issue was raised before the third timeout");

        await rig.StepToTickAsync(3);
        rig.AssertRequests(1, "at the third consecutive timeout");
        Assert.Equal(rig.TickAt(3), rig.Requests[0]);

        var issue = rig.Issue;
        Assert.NotNull(issue);
        Assert.Equal("rclone.mount-calls-stuck", issue.Code);
        Assert.Equal(HealthLevel.Degraded, issue.Severity);
        Assert.False(string.IsNullOrWhiteSpace(issue.Detail));
    }

    /// <summary>Bug caught: the startup crash-recovery <c>mount/listmounts</c> counted as one of the three
    /// (the spec says only <c>ReconcileAsync</c>'s call counts), so the restart comes a tick early.</summary>
    [Fact]
    public async Task The_startup_listmounts_timeout_is_not_counted()
    {
        var rig = OnDemandOnly();
        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StartAsync();
        Assert.Contains(rig.Rclone.ListMountsLog, e => e.Outcome == ListMountsMode.Timeout);

        await rig.StepToTickAsync(2);
        rig.AssertRequests(0, "startup timeout + two reconciliation timeouts");
        Assert.Null(rig.Issue);

        await rig.StepToTickAsync(3);
        rig.AssertRequests(1, "the third reconciliation timeout");
    }

    /// <summary>Bug caught: a restart for every run of three timeouts, or one per ten minutes, within a
    /// single episode (the spec: one restart per episode; if rcd still times out a person acts); or the
    /// issue dropped while the timeouts continue.</summary>
    [Fact]
    public async Task An_episode_that_outlasts_its_restart_is_not_restarted_again_and_keeps_its_issue()
    {
        var rig = OnDemandOnly();
        await rig.StartAsync();
        rig.Rclone.Mode = ListMountsMode.Timeout;

        await rig.StepToTickAsync(3);
        rig.AssertRequests(1, "threshold");

        await rig.StepAsync(TimeSpan.FromMinutes(25));
        rig.AssertRequests(1, "25 more minutes of timeouts in the same episode");
        Assert.NotNull(rig.Issue);
        Assert.Equal(HealthLevel.Degraded, rig.Issue.Severity);
    }

    /// <summary>Bug caught: a non-timeout failure treated as a timeout (e.g. counting every
    /// <c>RcloneRcException</c>, of which <c>RcloneRcTimeoutException</c> is a subclass), or a non-timeout
    /// failure that does not reset the run of consecutive timeouts.</summary>
    [Theory]
    [InlineData(ListMountsMode.ConnectionRefused)]
    [InlineData(ListMountsMode.HttpError)]
    [InlineData(ListMountsMode.UnusableResponse)]
    public async Task A_non_timeout_failure_between_timeouts_resets_the_run(ListMountsMode other)
    {
        var rig = OnDemandOnly();
        await rig.StartAsync();

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(2);           // T T
        rig.Rclone.Mode = other;
        await rig.StepToTickAsync(3);           // X
        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(5);           // T T
        rig.AssertRequests(0, $"T T {other} T T");
        Assert.False(rig.IssueEverReported, $"issue raised for T T {other} T T");

        await rig.StepToTickAsync(6);           // T: three in a row
        rig.AssertRequests(1, "three consecutive timeouts after the reset");
        Assert.Equal(rig.TickAt(6), rig.Requests[0]);
    }

    /// <summary>Bug caught: alternating failures accumulating into a restart (a counter that only counts
    /// timeouts but never resets on the other failures).</summary>
    [Fact]
    public async Task Alternating_timeouts_and_refusals_never_trigger()
    {
        var rig = OnDemandOnly();
        await rig.StartAsync();

        for (var k = 1; k <= 12; k++)
        {
            rig.Rclone.Mode = k % 2 == 1 ? ListMountsMode.Timeout : ListMountsMode.ConnectionRefused;
            await rig.StepToTickAsync(k);
        }

        rig.AssertRequests(0, "six timeouts alternating with six refusals");
        Assert.False(rig.IssueEverReported);
    }

    /// <summary>Bug caught: a successful listmounts that does not reset the run.</summary>
    [Fact]
    public async Task An_answer_between_timeouts_resets_the_run()
    {
        var rig = OnDemandOnly();
        await rig.StartAsync();

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(2);
        rig.Rclone.Mode = ListMountsMode.Answer;
        await rig.StepToTickAsync(3);
        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(5);
        rig.AssertRequests(0, "T T answer T T");

        await rig.StepToTickAsync(6);
        rig.AssertRequests(1, "T T T after the answer");
    }

    /// <summary>Bug caught: a non-timeout failure that ends the episode, so an rcd that refuses connections
    /// while it is restarted and then times out again buys a second restart (explicitly ruled out by the
    /// spec); or that clears the issue (only an answer clears it).</summary>
    [Fact]
    public async Task Refusals_inside_an_episode_neither_end_it_nor_clear_its_issue()
    {
        var rig = OnDemandOnly();
        await rig.StartAsync();

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(3);
        rig.AssertRequests(1, "threshold");

        rig.Rclone.Mode = ListMountsMode.ConnectionRefused;
        await rig.StepToTickAsync(5);
        Assert.NotNull(rig.Issue);

        // Back to timeouts for well past the ten-minute limit: were the episode over, three new timeouts
        // would start a second one and its restart would be requested once the limit lapsed.
        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToAsync(rig.TickAt(3) + TimeSpan.FromMinutes(14));
        rig.AssertRequests(1, "refusals then timeouts, all one episode");
        Assert.NotNull(rig.Issue);

        rig.Rclone.Mode = ListMountsMode.Answer;
        await rig.StepAsync(StuckMountCallsRig.Tick);
        Assert.Null(rig.Issue);
    }

    /// <summary>Bug caught: the issue never cleared by an answer; the per-episode restart allowance kept for
    /// the supervisor's lifetime (so a later, separate episode gets no restart); or a stale outcome from
    /// the previous episode's restart carried into the next episode's issue.</summary>
    [Fact]
    public async Task An_answer_ends_the_episode_and_a_later_episode_gets_its_own_restart()
    {
        var rig = OnDemandOnly();
        await rig.StartAsync();

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(3);
        rig.AssertRequests(1, "first episode");
        var firstEpisodeFinalDetail = rig.Issue!.Detail;

        // Stay stuck past the ten-minute limit (tick 25 is 11 minutes after tick 3), then one answer.
        await rig.StepToTickAsync(25);
        firstEpisodeFinalDetail = rig.Issue!.Detail;
        rig.Rclone.Mode = ListMountsMode.Answer;
        await rig.StepToTickAsync(26);
        Assert.Null(rig.Issue);
        rig.AssertRequests(1, "the answer itself requests nothing");

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(28);
        rig.AssertRequests(1, "two timeouts into the second episode");

        // Hold the second restart so its own outcome cannot have reworded the issue yet: what it says now
        // is about a restart only requested, so it must not read like the first episode's finished one.
        var second = rig.Restarter.HoldNextCall();
        await rig.StepToTickAsync(29);
        rig.AssertRequests(2, "third timeout of the second episode, more than ten minutes after the first restart");
        Assert.Equal(rig.TickAt(29), rig.Requests[1]);
        Assert.NotNull(rig.Issue);
        Assert.True(firstEpisodeFinalDetail != rig.Issue.Detail,
            "the second episode's issue, with its restart only requested, reads exactly as the first episode's " +
            "did after its restart finished:" + Environment.NewLine + rig.IssueHistory());

        second.SetResult(true);
        await rig.SettleRestartAsync();
    }

    /// <summary>Bug caught: the trigger moving hosts (draining mounted hosts, marking hosts unreachable),
    /// unmounting anything itself, or stopping a mounted host's probes. The spec: no state or transition
    /// is added, mounted drives keep working.</summary>
    [Fact]
    public async Task The_trigger_changes_no_host_state_and_unmounts_nothing()
    {
        var rig = new StuckMountCallsRig(
            HostFixtures.Persistent("alpha", drive: "P:"),
            HostFixtures.OnDemand("od", drive: "Q:"));
        await rig.StartAsync();
        Assert.Equal(MountState.Mounted, rig.State("alpha"));
        Assert.Equal(MountState.Ready, rig.State("od"));

        var transitionsBefore = rig.Supervisor.GetTransitionHistory().Count;
        var unmountsBefore = rig.Inner.UnmountCalls.Count;

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(3);
        rig.AssertRequests(1, "threshold");
        var shallowProbesAtRequest = rig.Probe.ShallowProbeCalls.Count;

        await rig.StepAsync(TimeSpan.FromMinutes(3));

        Assert.Equal(MountState.Mounted, rig.State("alpha"));
        Assert.Equal(MountState.Ready, rig.State("od"));
        Assert.Equal(transitionsBefore, rig.Supervisor.GetTransitionHistory().Count);
        Assert.Equal(unmountsBefore, rig.Inner.UnmountCalls.Count);
        Assert.True(rig.Probe.ShallowProbeCalls.Count > shallowProbesAtRequest,
            "the mounted host stopped being probed after the trigger");
    }
}
