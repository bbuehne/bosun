using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor.Independent.StuckMountCalls;

/// <summary>
/// bs-92d: "a stuck drain is bs-7nc's job". A reconciliation timeout is not counted while any host is
/// <c>Draining</c>: the count is SET TO 0, the drain keeps bs-7nc's two minutes after its forced unmount
/// and bs-7nc's restart unchanged (not held back by this trigger), and counting starts again once no host
/// is draining. An episode already under way keeps its issue and its spent restart whatever the hosts do.
/// </summary>
/// <remarks>Written from the spec by the test author, independently of the implementer's tests.</remarks>
public sealed class DrainInteractionSpecTests
{
    /// <summary>bs-7nc's request comes at the first 5-second drain retry at or after the mark; one second of
    /// step granularity on top.</summary>
    private static readonly TimeSpan RetrySlack = TimeSpan.FromSeconds(6);

    /// <summary>bs-7nc: counted from the escalation (the spec value, not the product constant).</summary>
    private static readonly TimeSpan TwoMinutes = TimeSpan.FromMinutes(2);

    private static StuckMountCallsRig MountedAlpha() => new(HostFixtures.Persistent("alpha", drive: "P:"));

    /// <summary>Bug caught: timeouts counted while a host drains, so this trigger fires first (within the
    /// drain's first 90 s), raises <c>rclone.mount-calls-stuck</c> and holds bs-7nc's restart back for ten
    /// minutes; or bs-7nc's own restart no longer requested two minutes after the escalation.</summary>
    [Fact]
    public async Task Timeouts_during_a_stuck_drain_are_left_to_the_stuck_drain_restart()
    {
        var rig = MountedAlpha();
        await rig.StartAsync();
        Assert.Equal(MountState.Mounted, rig.State("alpha"));

        // rcd's mount lock is held: listmounts times out, so the drain can never be confirmed. The drain
        // starts just before tick 1, so ticks 1-3 all time out while it is under way.
        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToAsync(rig.TickAt(1) - TimeSpan.FromSeconds(20));
        var escalated = await rig.UnmountAndWaitForEscalationAsync("alpha", "P:");

        await rig.StepToTickAsync(4);
        Assert.True(rig.AnyDraining);
        Assert.True(rig.Requests.All(r => r >= escalated + TwoMinutes),
            $"a restart was requested before bs-7nc's two minutes (escalated {rig.Describe(escalated)}): " +
            string.Join(", ", rig.Requests.Select(rig.Describe)));
        Assert.False(rig.IssueEverReported, "rclone.mount-calls-stuck raised while a host was draining");

        // bs-7nc unchanged: one restart, two minutes after the escalation, at a drain retry.
        await rig.StepToAsync(escalated + TwoMinutes + RetrySlack);
        rig.AssertRequests(1, "bs-7nc's stuck-drain restart");
        Assert.InRange(rig.Requests[0], escalated + TwoMinutes,
            escalated + TwoMinutes + RetrySlack);
        Assert.NotNull(rig.DrainIssue);

        // And never this trigger's issue, however long the drain stays stuck.
        await rig.StepAsync(TimeSpan.FromMinutes(6));
        Assert.True(rig.AnyDraining);
        Assert.False(rig.IssueEverReported, "rclone.mount-calls-stuck raised while a host was draining");
        rig.AssertRequests(1, "one stuck drain, one restart");
    }

    /// <summary>Bug caught: a drain that PAUSES the count instead of resetting it (the spec: "the count is
    /// set to 0 instead"), so two timeouts before a drain and one after it make three and fire a restart for
    /// a run that a drain interrupted. Also caught: counting never starting again after the drain.</summary>
    [Fact]
    public async Task A_drain_in_the_middle_of_a_run_resets_the_count_and_counting_restarts_after_it()
    {
        var rig = MountedAlpha();
        await rig.StartAsync();

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(2);                                   // T T, no drain
        rig.AssertRequests(0, "two timeouts");

        await rig.StepToAsync(rig.TickAt(2) + TimeSpan.FromSeconds(5));
        await rig.RunAsync(() => rig.Supervisor.RequestUnmountAsync("alpha"));
        Assert.Equal(MountState.Draining, rig.State("alpha"));

        await rig.StepToTickAsync(3);                                   // T while draining
        Assert.True(rig.AnyDraining);
        rig.AssertRequests(0, "a timeout while draining is not the third");
        Assert.False(rig.IssueEverReported);

        // Let the drain confirm between ticks, then rcd's lock is held again before the next tick.
        await rig.StepAsync(TimeSpan.FromSeconds(1));
        rig.Rclone.Mode = ListMountsMode.Answer;
        Assert.True(await rig.StepUntilAsync(() => !rig.AnyDraining, TimeSpan.FromSeconds(15)), "the drain never confirmed");
        rig.Rclone.Mode = ListMountsMode.Timeout;
        Assert.True(rig.Now < rig.TickAt(4), "test set-up: the drain must end before tick 4");

        await rig.StepToTickAsync(5);                                   // T T after the drain
        rig.AssertRequests(0, "two timeouts after the drain (the count was reset by it)");
        Assert.False(rig.IssueEverReported);

        await rig.StepToTickAsync(6);                                   // third after the drain
        rig.AssertRequests(1, "three timeouts with no drain under way");
        Assert.NotNull(rig.Issue);
    }

    /// <summary>Bug caught: a drain that starts during an episode clears the issue or "refunds" the spent
    /// restart (the spec: the episode keeps both until a listmounts answers, whatever the hosts do), or
    /// this trigger requests a second restart within the shared ten minutes while the drain is under way.</summary>
    [Fact]
    public async Task A_drain_starting_mid_episode_keeps_the_issue_and_the_spent_restart()
    {
        var rig = new StuckMountCallsRig(
            HostFixtures.Persistent("alpha", drive: "P:"),
            HostFixtures.OnDemand("od", drive: "Q:"));
        await rig.StartAsync();

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(3);
        rig.AssertRequests(1, "threshold");
        var restartedAt = rig.Requests[0];

        await rig.StepAsync(TimeSpan.FromSeconds(10));
        await rig.RunAsync(() => rig.Supervisor.RequestUnmountAsync("alpha"));
        Assert.Equal(MountState.Draining, rig.State("alpha"));

        // Throughout the drain, still inside the ten minutes: the issue stays, nothing new is requested.
        while (rig.Now < restartedAt + StuckMountCallsRig.TenMinutes - TimeSpan.FromSeconds(1))
        {
            await rig.StepAsync(TimeSpan.FromSeconds(1));
            Assert.True(rig.Issue is not null, $"issue cleared at {rig.Describe(rig.Now)} with no listmounts answer:" +
                Environment.NewLine + rig.IssueHistory());
        }

        rig.AssertRequests(1, "inside the shared ten minutes");
        Assert.True(rig.AnyDraining, "test set-up: the drain should still be unconfirmed (listmounts times out)");
    }
}
