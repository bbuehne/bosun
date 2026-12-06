using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Independent.SuspendPreempt;
using static Bosun.Tests.Supervisor.Independent.SuspendBatchEdgeCases.BatchEdgeCaseSpec;
using static Bosun.Tests.Supervisor.Independent.SuspendSweep.SweepSpec;
using static Bosun.Tests.Supervisor.Independent.SuspendSweepAlreadyDraining.AlreadyDrainingSpec;

namespace Bosun.Tests.Supervisor.Independent.SuspendBatchEdgeCases;

/// <summary>
/// bs-mua.2 point 4. docs/ARCHITECTURE.md §4 rule 5: "A host already escalated is left alone (it is already on the
/// forced path). That check is needed, not redundant: escalation is decided when a drain step's unmount returns, so
/// a step stuck in rcd when suspend arrives can escalate after arrival plus the budget, and without the check the
/// batch would send that host an ordinary unmount on top of its forced one."
/// </summary>
/// <remarks>
/// <c>ReissueInTheArrivalBatchSpecTests.An_already_escalated_host_gets_no_reissue_and_is_not_escalated_again</c>
/// (bs-mua.1) covers a host that escalated BEFORE the suspend arrived. That case does not need the check: its
/// deadline (drain start + 10 s) is already before arrival + budget, so the budget would not shorten it anyway.
/// This test builds the one case where only the check stops the re-issue: the host escalates AFTER the suspend
/// arrived, while the suspend waits on the channel behind the host's own drain step.
/// </remarks>
public sealed class EscalatedWhileSuspendWaitsSpecTests
{
    /// <summary>
    /// <b>Protects:</b> "a host already escalated is left alone" in the case that makes the check load-bearing.
    /// delta is Draining (user unmount at t0, never takes effect). Its own drain-retry step at t0 + 5 is stuck in
    /// <c>mount/unmount</c> when suspend arrives at t0 + 6 (budget deadline t0 + 9). rcd frees at t0 + 10.5: the
    /// step sees the drive still listed past its ordinary 10 s deadline and escalates (forced unmount) BEFORE the
    /// suspend action runs. The suspend batch must then send delta nothing: the only unmount after the suspend was
    /// called is the step's forced one.
    /// <b>Catches:</b> dropping the escalated-host filter from the already-Draining list. Without it, the budget
    /// (t0 + 9) is sooner than the ordinary deadline (t0 + 10), so delta counts as "shortened" and the batch sends it
    /// an ordinary unmount right after its forced one (two unmounts for a host already on the forced path).
    /// Verified load-bearing on 2026-12-06 by removing <c>&amp;&amp; !h.DrainEscalated</c> from that filter in
    /// <c>MountSupervisor.RunSuspendAsync</c>: this test then fails.
    /// </summary>
    [Fact]
    public async Task A_host_whose_stuck_step_escalates_after_the_suspend_arrived_gets_no_ordinary_unmount_from_the_batch()
    {
        var h = NewHarness(OnDemand("delta", "P:"));
        await h.StartAsync();
        await UserMountAsync(h, "delta");
        var t0 = await UserUnmountUnconfirmedAsync(h, "delta", "P:", int.MaxValue);

        // delta's own retry step, caught inside its mount/unmount before the ordinary deadline.
        var stepCall = h.HRclone.HoldNextAt(OnCancel.Ignore, "unmount", "P:");
        var pump = await CatchOwnDrainStepAsync(h, stepCall, t0.AddSeconds(OrdinaryDeadlineSeconds - 1));
        var stepAt = h.Now;

        // Suspend arrives one second later, on its own thread, while the channel is blocked on the step.
        StallUntil(h, pump, stepAt.AddSeconds(1), () => { });
        var arrival = h.Now;
        var mark = Mark(h);
        var suspend = SuspendCaller.Call(h.Supervisor);
        Assert.False(stepCall.CancellationRequested, "setup: the suspend cancelled a drain's unmount in flight");
        Assert.True(
            arrival.AddSeconds(Budget) < t0.AddSeconds(OrdinaryDeadlineSeconds),
            "setup: the budget must be sooner than the ordinary deadline, or the filter is not what stops the re-issue");

        // rcd holds the step past BOTH arrival + budget and the ordinary deadline.
        var freedAt = t0.AddSeconds(OrdinaryDeadlineSeconds) + TimeSpan.FromMilliseconds(500);
        Assert.True(freedAt > arrival.AddSeconds(Budget), "setup: the step must return after arrival + budget");
        StallUntil(h, pump, freedAt, () => Assert.Equal(0, UnmountsSince(h, mark, "P:")));
        stepCall.Release(); // rcd answers; the drive is still listed
        await h.FinishAsync(pump, "the suspend never ran after delta's step returned", suspend);

        // The step escalated when it returned, before the suspend action ran.
        AssertEscalatedOnceNear(h, "delta", freedAt, TimeSpan.Zero, t0);

        var times = UnmountTimesSince(h, mark, "P:");
        Assert.True(
            times.Count == 1 && times[0] == freedAt,
            "after the suspend was called delta should have had exactly one unmount, its step's forced one at " +
            $"+{(freedAt - t0).TotalSeconds:0.###} s; saw {Offsets(times, t0)} (an extra one means the suspend batch " +
            "re-issued an ordinary unmount to a host already on the forced path)");
        Assert.Equal(MountState.Draining, h.State("delta"));
        Assert.Equal([DrainCause.UserUnmount], h.DrainCauses("delta"));
        Assert.Empty(LoopFaults(h));
    }
}
