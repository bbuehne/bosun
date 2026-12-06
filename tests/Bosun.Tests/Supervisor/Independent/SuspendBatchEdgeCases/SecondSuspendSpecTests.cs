using Bosun.Supervisor;
using static Bosun.Tests.Supervisor.Independent.SuspendBatchEdgeCases.BatchEdgeCaseSpec;
using static Bosun.Tests.Supervisor.Independent.SuspendSweep.SweepSpec;
using static Bosun.Tests.Supervisor.Independent.SuspendSweepAlreadyDraining.AlreadyDrainingSpec;

namespace Bosun.Tests.Supervisor.Independent.SuspendBatchEdgeCases;

/// <summary>
/// bs-mua.2 point 1, a second suspend. docs/ARCHITECTURE.md §4 rule 5: "'Already sooner' means sooner than the
/// deadline in force, including one an earlier suspend shortened, so a second suspend re-issues nothing to a host
/// the first suspend swept or shortened and still unconfirmed: that host's deadline (first arrival plus the
/// budget) is always the earlier one", and "a second suspend never moves a deadline later". (Windows can deliver
/// PBT_APMSUSPEND twice.)
/// </summary>
/// <remarks>
/// The offset of the second suspend runs from 0 (the same instant) to just under the budget, so the host is
/// still unconfirmed and not yet escalated when it arrives. Escalation is observed through the warning log line
/// naming the host.
/// </remarks>
public sealed class SecondSuspendSpecTests
{
    /// <summary>
    /// <b>Protects:</b> I8 without double work: a host the FIRST suspend swept (<c>Mounted -&gt; Draining</c>,
    /// cause Suspend) and still unconfirmed is not sent another unmount by a second suspend, and its forced unmount
    /// stays on the first suspend's deadline (first arrival + budget), not the second's.
    /// <b>Catches:</b> a second suspend that treats a swept host as "already Draining for an ordinary reason" and
    /// compares its own deadline against the ordinary 10 s one (it would re-issue the unmount, and its batch would
    /// verify and escalate the host a second time); and a deadline recomputed from the latest suspend (escalation
    /// at second arrival + budget, later than the first suspend promised).
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    [InlineData(2900)]
    public async Task A_host_the_first_suspend_swept_is_not_reissued_by_a_second_and_keeps_its_deadline(int secondAfterMs)
    {
        var h = NewHarness(Persistent("alpha", "M:"));
        await h.StartAsync();
        Assert.Equal(MountState.Mounted, h.State("alpha"));
        h.Rclone.ConfirmUnmountAtCall("M:", int.MaxValue); // never confirms: the host stays Draining

        var first = h.Now;
        await h.SuspendAsync();
        Assert.Equal(1, UnmountsAt(h, "M:", first));
        Assert.Equal([DrainCause.Suspend], h.DrainCauses("alpha"));

        await h.AdvanceAsync(TimeSpan.FromMilliseconds(secondAfterMs), Fine);
        Assert.Equal(MountState.Draining, h.State("alpha"));
        Assert.Empty(h.EscalationTimes("alpha")); // precondition: unconfirmed, not escalated

        var mark = Mark(h);
        var second = h.Now;
        await h.SuspendAsync();

        Assert.True(
            UnmountsSince(h, mark, "M:") == 0,
            $"the second suspend (at +{(second - first).TotalSeconds:0.###} s) re-issued the swept host's unmount: " +
            Offsets(UnmountTimesSince(h, mark, "M:"), first));
        Assert.Empty(h.EscalationTimes("alpha"));

        await h.AdvanceAsync(TimeSpan.FromSeconds(Budget + 5), Fine);
        AssertEscalatedOnceNear(h, "alpha", first.AddSeconds(Budget), Fine, first);
        var early = UnmountTimesSince(h, mark, "M:").Where(t => t < first.AddSeconds(Budget)).ToList();
        Assert.True(early.Count == 0, $"unmounts before the first suspend's deadline: {Offsets(early, first)}");
        Assert.Equal([DrainCause.Suspend], h.DrainCauses("alpha"));
        Assert.Equal(MountState.Draining, h.State("alpha")); // I2: never believed gone while listed
        Assert.Empty(LoopFaults(h));
    }

    /// <summary>
    /// <b>Protects:</b> the same rule for a host already <c>Draining</c> for an ORDINARY reason (a user unmount)
    /// whose deadline the first suspend shortened to first arrival + budget: a second suspend compares against that
    /// shortened deadline, so it re-issues nothing and leaves the deadline where it is. The drain keeps its cause.
    /// <b>Catches:</b> a second suspend that compares against the drain's ORIGINAL ordinary deadline (drain start +
    /// 10 s): second arrival + budget is sooner than that, so it would re-issue the unmount and move the forced
    /// unmount to second arrival + budget, later than the deadline already in force.
    /// </summary>
    /// <remarks>
    /// Overlaps <c>ReissueInTheArrivalBatchSpecTests.A_second_suspend_a_moment_later_reissues_nothing_and_moves_no_deadline</c>
    /// (bs-mua.1, one offset, with a swept host beside it). This one has no swept host, so the batch would contain
    /// only this host, and covers the same instant and just under the budget.
    /// </remarks>
    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    [InlineData(2900)]
    public async Task A_host_the_first_suspend_shortened_is_not_reissued_by_a_second_and_keeps_its_deadline(int secondAfterMs)
    {
        var h = NewHarness(OnDemand("delta", "P:"));
        await h.StartAsync();
        await UserMountAsync(h, "delta");
        var t0 = await UserUnmountUnconfirmedAsync(h, "delta", "P:", int.MaxValue);
        await h.AdvanceAsync(TimeSpan.FromSeconds(1), Fine);

        var first = h.Now;
        await h.SuspendAsync();
        Assert.Equal(1, UnmountsAt(h, "P:", first)); // the first suspend shortened t0+10 to first+3 and re-issued

        await h.AdvanceAsync(TimeSpan.FromMilliseconds(secondAfterMs), Fine);
        Assert.Empty(h.EscalationTimes("delta"));
        var mark = Mark(h);
        var second = h.Now;
        Assert.True(
            second.AddSeconds(Budget) < t0.AddSeconds(OrdinaryDeadlineSeconds),
            "setup: the second suspend's deadline must be sooner than the ORIGINAL ordinary one, or the test is vacuous");

        await h.SuspendAsync();

        Assert.True(
            UnmountsSince(h, mark, "P:") == 0,
            $"the second suspend (at +{(second - first).TotalSeconds:0.###} s) re-issued the shortened host's unmount: " +
            Offsets(UnmountTimesSince(h, mark, "P:"), first));

        await h.AdvanceAsync(TimeSpan.FromSeconds(Budget + 5), Fine);
        AssertEscalatedOnceNear(h, "delta", first.AddSeconds(Budget), Fine, first);
        var early = UnmountTimesSince(h, mark, "P:").Where(t => t < first.AddSeconds(Budget)).ToList();
        Assert.True(early.Count == 0, $"unmounts before the first suspend's deadline: {Offsets(early, first)}");
        Assert.Equal([DrainCause.UserUnmount], h.DrainCauses("delta"));
        Assert.Empty(LoopFaults(h));
    }
}
