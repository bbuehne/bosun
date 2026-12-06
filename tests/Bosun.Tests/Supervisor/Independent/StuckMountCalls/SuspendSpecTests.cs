using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor.Independent.StuckMountCalls;

/// <summary>
/// bs-92d and Invariant I8: nothing is counted or requested while a suspend is pending or in force; a
/// failure that a suspend preempted does not count; a resume resets the count to 0 (the hours asleep and
/// the first calls after the network returns are not stuck time).
/// </summary>
/// <remarks>
/// Written from the spec by the test author, independently of the implementer's tests. The spec does not
/// say whether the resume's own re-derivation <c>mount/listmounts</c> is the first counted call after the
/// reset or is itself exempt; the resume tests accept either and pin what both readings forbid.
/// </remarks>
public sealed class SuspendSpecTests
{
    private static StuckMountCallsRig OnDemandOnly() => new(HostFixtures.OnDemand("od", drive: "Q:"));

    /// <summary>Bug caught: a restart requested while suspended (I8); or the count carried across the sleep,
    /// so the first timeout after the resume is "the third" and fires at once.</summary>
    [Fact]
    public async Task Two_timeouts_then_a_sleep_then_timeouts_after_resume_start_again_from_zero()
    {
        var rig = OnDemandOnly();
        await rig.StartAsync();

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(2);
        await rig.StepAsync(TimeSpan.FromSeconds(5));
        await rig.RunAsync(() => rig.Supervisor.SuspendAsync());

        // Asleep for a while; the clock moves, the ticks may fire, nothing may be requested.
        await rig.StepAsync(TimeSpan.FromMinutes(15));
        rig.AssertRequests(0, "while suspended");
        Assert.False(rig.IssueEverReported, "issue raised while suspended");

        await rig.RunAsync(() => rig.Supervisor.ResumeAsync());
        rig.AssertRequests(0, "at the resume (the count must have been reset)");
        Assert.False(rig.IssueEverReported);

        var resumedAt = rig.Now;
        var firstTick = rig.FirstTickAfter(resumedAt);
        await rig.StepToAsync(firstTick);
        rig.AssertRequests(0, "the first tick after the resume: at most two timeouts since the reset");

        // Under either reading the third counted timeout has happened by the second tick after the resume
        // (resume call counted) or the third (resume call exempt).
        await rig.StepToAsync(firstTick + (StuckMountCallsRig.Tick * 2));
        rig.AssertRequests(1, "three ticks after the resume");
        Assert.True(rig.Requests[0] == firstTick + StuckMountCallsRig.Tick || rig.Requests[0] == firstTick + (StuckMountCallsRig.Tick * 2),
            $"requested at {rig.Describe(rig.Requests[0])}, resumed at {rig.Describe(resumedAt)}");
        Assert.NotNull(rig.Issue);
    }

    /// <summary>Bug caught: the third timeout counted although a suspend arrived while its call was in
    /// flight (the spec: a failure a suspend preempted does not count), which would request a restart
    /// during the suspend, against I8.</summary>
    [Fact]
    public async Task A_third_timeout_whose_tick_a_suspend_preempted_does_not_count()
    {
        var rig = OnDemandOnly();
        await rig.StartAsync();

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(2);
        await rig.StepToAsync(rig.TickAt(3) - TimeSpan.FromSeconds(1));

        // Tick 3's listmounts is held open; the suspend arrives while it is in flight; then it times out.
        var held = rig.Rclone.HoldNextListMounts();
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        var pump = rig.Supervisor.DrainAsync();
        Assert.False(pump.IsCompleted, "test set-up: tick 3 should be waiting in its held listmounts");

        var suspend = rig.Supervisor.SuspendAsync();
        held.SetResult(ListMountsMode.Timeout);
        await pump.WaitAsync(StuckMountCallsRig.Guard);
        await rig.PumpAsync();
        await suspend.WaitAsync(StuckMountCallsRig.Guard);
        await rig.PumpAsync();

        rig.AssertRequests(0, "the preempted third timeout");
        Assert.False(rig.IssueEverReported, "issue raised for a timeout a suspend preempted");

        await rig.StepAsync(TimeSpan.FromMinutes(5));
        rig.AssertRequests(0, "while suspended");
        Assert.False(rig.IssueEverReported);
    }

    /// <summary>Bug caught: a sleep and wake buying a second automatic restart for the same stuck rcd (the
    /// resume resets the COUNT; the episode ends only when a listmounts answers), or the resume clearing
    /// the issue of an episode still under way. See the class remarks for the interpretation.</summary>
    [Fact]
    public async Task An_episode_in_force_across_a_sleep_keeps_its_issue_and_is_not_restarted_again()
    {
        var rig = OnDemandOnly();
        await rig.StartAsync();

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(3);
        rig.AssertRequests(1, "threshold");

        await rig.StepAsync(TimeSpan.FromSeconds(10));
        await rig.RunAsync(() => rig.Supervisor.SuspendAsync());
        await rig.StepAsync(TimeSpan.FromMinutes(12));     // past the ten-minute limit while asleep
        rig.AssertRequests(1, "while suspended");
        await rig.RunAsync(() => rig.Supervisor.ResumeAsync());

        await rig.StepAsync(TimeSpan.FromMinutes(5));
        rig.AssertRequests(1, "the same episode continues after the resume");
        Assert.NotNull(rig.Issue);
    }
}
