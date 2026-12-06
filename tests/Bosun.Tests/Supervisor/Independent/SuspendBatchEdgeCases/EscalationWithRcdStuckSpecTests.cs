using Bosun.Rclone;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Independent.SuspendPreempt;
using static Bosun.Tests.Supervisor.Independent.SuspendBatchEdgeCases.BatchEdgeCaseSpec;
using static Bosun.Tests.Supervisor.Independent.SuspendSweep.SweepSpec;
using static Bosun.Tests.Supervisor.Independent.SuspendSweepAlreadyDraining.AlreadyDrainingSpec;

namespace Bosun.Tests.Supervisor.Independent.SuspendBatchEdgeCases;

/// <summary>
/// bs-mua.2 point 3. docs/ARCHITECTURE.md §4 rule 5, for a host already <c>Draining</c> whose deadline the suspend
/// budget shortened: "The supervisor re-issues the unmount at once, in the sweep's batch. If that request returns
/// before the new deadline, the next check is aimed at the deadline; if it returns after it (a stuck rcd), the host
/// escalates as soon as it returns, which can be well past arrival plus the budget."
/// </summary>
/// <remarks>
/// Every test here: one on-demand host, user-unmounted at t0 (the unmount never takes effect), suspend arriving at
/// t0 + 1 s, so the budget shortens its deadline from t0 + 10 to arrival + 3 and the host is re-driven. Its
/// re-issued <c>mount/unmount</c> is held in rcd (<see cref="OnCancel.Ignore"/>, holding rcd's mount lock) and the
/// fake clock is moved with no second consumer while it is held.
/// </remarks>
public sealed class EscalationWithRcdStuckSpecTests
{
    private sealed record Setup(PreemptSpecHarness H, Hold Reissue, Task Suspend, Task Pump, int Mark, DateTimeOffset Arrival);

    private static async Task<Setup> ReissueHeldAsync()
    {
        var h = NewHarness(OnDemand("delta", "P:"));
        await h.StartAsync();
        await UserMountAsync(h, "delta");
        var t0 = await UserUnmountUnconfirmedAsync(h, "delta", "P:", int.MaxValue);
        await h.AdvanceAsync(TimeSpan.FromSeconds(1), Fine);

        var reissue = h.HRclone.HoldNextAt(OnCancel.Ignore, "unmount", "P:");
        var mark = Mark(h);
        var arrival = h.Now;
        Assert.True(
            arrival.AddSeconds(Budget) < t0.AddSeconds(OrdinaryDeadlineSeconds),
            "setup: the budget must shorten delta's deadline, or delta is not re-driven");

        var suspend = SuspendCaller.Call(h.Supervisor);
        var pump = h.StartPump();
        await PreemptSpecHarness.ArrivedAsync(reissue, "delta's re-issued unmount in the suspend batch");
        Assert.Equal(1, UnmountsSince(h, mark, "P:"));
        return new Setup(h, reissue, suspend, pump, mark, arrival);
    }

    /// <summary>Nothing has escalated delta and no further unmount has left Bosun while the re-issue is held.</summary>
    private static Action NothingYet(Setup s) => () =>
    {
        Assert.True(
            s.H.EscalationTimes("delta").Count == 0,
            $"delta escalated at +{(s.H.Now - s.Arrival).TotalSeconds:0.###} s, while its re-issued unmount was still held in rcd");
        Assert.Equal(1, UnmountsSince(s.H, s.Mark, "P:"));
    };

    /// <summary>
    /// <b>Protects:</b> the documented timing with rcd stuck past the budget and freeing at arrival + 4 s: no forced
    /// unmount while the re-issue is held, then the forced unmount right when it returns (arrival + 4 s), not at
    /// arrival + budget, and exactly once.
    /// <b>Catches:</b> an escalation driven by its own timer at arrival + budget while the batch is still waiting
    /// (two unmounts for one drive from Bosun at once, against the "never in flight together" rule); and a batch
    /// that, after a request phase that ate the budget, defers the escalation to the next retry (5 s later) instead
    /// of doing it as soon as the request returns.
    /// </summary>
    [Fact]
    public async Task With_rcd_freeing_after_the_budget_the_reissued_host_escalates_when_its_request_returns()
    {
        var s = await ReissueHeldAsync();
        var freedAt = s.Arrival.AddSeconds(4);

        StallUntil(s.H, s.Pump, freedAt, NothingYet(s));
        s.Reissue.Release(); // rcd answers; the drive is still listed
        await s.H.FinishAsync(s.Pump, "the suspend never finished after rcd was free", s.Suspend);

        AssertEscalatedOnceNear(s.H, "delta", freedAt, TimeSpan.Zero, s.Arrival);
        var times = UnmountTimesSince(s.H, s.Mark, "P:");
        Assert.True(
            times.Count == 2 && times[0] == s.Arrival && times[1] == freedAt,
            $"expected the re-issue at +0 s and the forced unmount at +4 s; saw {Offsets(times, s.Arrival)}");
        Assert.Equal(MountState.Draining, s.H.State("delta")); // still listed: I2
        Assert.Empty(LoopFaults(s.H));
    }

    /// <summary>
    /// <b>Protects:</b> the same rule at the far end: rcd never answers and Bosun gives up at the 30 s call timeout
    /// (<see cref="RcloneRcTimeoutException"/>, rcd's work ending then too). The forced unmount follows the timeout
    /// at arrival + 30 s; nothing escalates earlier.
    /// <b>Catches:</b> a call-timeout failure treated as the end of the drain or as a reason to skip the escalation
    /// (no forced unmount at all), and an escalation that runs before the request phase returns.
    /// </summary>
    [Fact]
    public async Task With_rcd_stuck_until_the_call_timeout_the_reissued_host_escalates_at_the_timeout()
    {
        var s = await ReissueHeldAsync();
        var timeoutAt = s.Arrival.AddSeconds(30);

        StallUntil(s.H, s.Pump, timeoutAt, NothingYet(s));
        s.Reissue.Abandon(new RcloneRcTimeoutException("mount/unmount", TimeSpan.FromSeconds(30)));
        s.Reissue.FinishInRcd();
        await s.H.FinishAsync(s.Pump, "the suspend never finished after the re-issue timed out", s.Suspend);

        AssertEscalatedOnceNear(s.H, "delta", timeoutAt, TimeSpan.Zero, s.Arrival);
        var times = UnmountTimesSince(s.H, s.Mark, "P:");
        Assert.True(
            times.Count == 2 && times[0] == s.Arrival && times[1] == timeoutAt,
            $"expected the re-issue at +0 s and the forced unmount at +30 s; saw {Offsets(times, s.Arrival)}");
        Assert.Equal(MountState.Draining, s.H.State("delta"));
        Assert.Empty(LoopFaults(s.H));
    }

    /// <summary>
    /// <b>Protects:</b> the other half of the rule, which makes the two tests above conditional rather than "always
    /// escalate when the request returns": a re-issue that returns BEFORE the shortened deadline (rcd frees at
    /// arrival + 1 s) does not escalate then; the next check is aimed at the deadline, and the host escalates once,
    /// at arrival + budget.
    /// <b>Catches:</b> a batch that escalates every re-driven host as soon as its request returns regardless of the
    /// deadline (a forced unmount 2 s early), and a retry left on the fixed 5 s grid instead of aimed at the
    /// deadline (escalation at arrival + 6 s, possibly after the machine has slept).
    /// </summary>
    [Fact]
    public async Task With_rcd_freeing_before_the_budget_the_reissued_host_escalates_at_arrival_plus_budget()
    {
        var s = await ReissueHeldAsync();
        var freedAt = s.Arrival.AddSeconds(1);

        StallUntil(s.H, s.Pump, freedAt, NothingYet(s));
        s.Reissue.Release();
        await s.H.FinishAsync(s.Pump, "the suspend never finished after rcd was free", s.Suspend);
        Assert.Empty(s.H.EscalationTimes("delta"));
        Assert.Equal(1, UnmountsSince(s.H, s.Mark, "P:"));

        await s.H.AdvanceAsync(TimeSpan.FromSeconds(Budget + 3), Fine);
        AssertEscalatedOnceNear(s.H, "delta", s.Arrival.AddSeconds(Budget), Fine, s.Arrival);
        var between = UnmountTimesSince(s.H, s.Mark, "P:").Where(t => t > s.Arrival && t < s.Arrival.AddSeconds(Budget)).ToList();
        Assert.True(between.Count == 0, $"unmounts between the re-issue and the deadline: {Offsets(between, s.Arrival)}");
        Assert.Equal(MountState.Draining, s.H.State("delta"));
        Assert.Empty(LoopFaults(s.H));
    }
}
