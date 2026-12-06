using Bosun.Supervisor;
using static Bosun.Tests.Supervisor.Independent.SuspendSweep.SweepSpec;
using static Bosun.Tests.Supervisor.Independent.SuspendSweepAlreadyDraining.AlreadyDrainingSpec;

namespace Bosun.Tests.Supervisor.Independent.SuspendBatchEdgeCases;

/// <summary>
/// bs-mua.2 point 2. docs/ARCHITECTURE.md §4 rule 5: "A host left out of the batch this way [its ordinary deadline
/// already sooner] is not verified by the batch's <c>mount/listmounts</c> either, which lists only the batch's
/// drives: if its drive has gone, its own retry timer completes the drain."
/// </summary>
public sealed class LeftOutOfBatchSpecTests
{
    /// <summary>
    /// <b>Protects:</b> the documented split of responsibility: the batch's shared verification completes the
    /// batch's hosts only; a Draining host not in the batch, whose drive rclone no longer lists, completes its
    /// drain on its OWN retry timer (aimed at its ordinary deadline, drain start + 10 s), with no forced unmount,
    /// and its user unmount still parks it.
    /// <b>Catches:</b> a change that makes the batch's verification complete every Draining host whose drive is
    /// gone (the host would go Disabled at the suspend's arrival, which would contradict the spec as written: if
    /// that is wanted, rule 5 changes first); and a host left out of the batch whose own retry timer was disposed
    /// or re-aimed by the suspend (it would never complete, or complete at some other time, or escalate).
    /// </summary>
    [Fact]
    public async Task A_draining_host_left_out_of_the_batch_whose_drive_has_gone_completes_on_its_own_timer()
    {
        var h = NewHarness(Persistent("alpha", "M:"), OnDemand("delta", "P:"));
        await h.StartAsync();
        await UserMountAsync(h, "delta");
        var t0 = await UserUnmountUnconfirmedAsync(h, "delta", "P:", int.MaxValue);

        // Ordinary deadline t0 + 10; the suspend's would be t0 + 8 + 3 = t0 + 11. Nothing to shorten: not batched.
        await h.AdvanceAsync(TimeSpan.FromSeconds(8), TimeSpan.FromMilliseconds(100));
        Assert.Equal(MountState.Draining, h.State("delta"));
        Assert.Empty(h.EscalationTimes("delta"));

        // The drive disappears from rcd's mount table without another unmount from Bosun.
        h.Rclone.DropMountSilently("P:");
        var mark = Mark(h);
        var arrival = h.Now;
        await h.SuspendAsync();

        Assert.Equal(0, UnmountsSince(h, mark, "P:"));                   // not in the batch
        Assert.Equal(1, UnmountsSince(h, mark, "M:"));                   // the batch did run (alpha swept)...
        Assert.Equal(1, ListMountsSince(h, mark));                       // ...and verified, with P: already gone
        Assert.Equal(MountState.Disabled, h.State("alpha"));
        Assert.True(
            h.State("delta") == MountState.Draining,
            $"delta was completed by the suspend batch at arrival (+{(arrival - t0).TotalSeconds:0.###} s), not by its own timer");

        await h.AdvanceAsync(TimeSpan.FromSeconds(5), Fine);
        var completion = h.Transitions("delta").Last();
        Assert.True(
            completion is { From: MountState.Draining, To: MountState.Disabled },
            $"delta's drain did not complete on its own timer; last transition {completion.From} -> {completion.To}");
        Assert.True(
            (completion.TimestampUtc - t0.AddSeconds(OrdinaryDeadlineSeconds)).Duration() <= Fine,
            $"delta completed at +{(completion.TimestampUtc - t0).TotalSeconds:0.###} s after its drain began; expected its " +
            $"own timer at +{OrdinaryDeadlineSeconds} s");
        Assert.Empty(h.EscalationTimes("delta"));
        Assert.True(h.Snapshot("delta").UserParked, "delta: the user's unmount must still park the host");
        Assert.Equal([DrainCause.UserUnmount], h.DrainCauses("delta"));
        Assert.Empty(LoopFaults(h));
    }
}
