using Bosun.Tests.Supervisor.Independent.StuckMountCalls;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor.Independent.ReconcileWhileSuspended;

/// <summary>
/// The bs-bx06 amendment against the case that motivated it, an rcd whose mount calls hang (each
/// <c>mount/listmounts</c> times out), and its interplay with bs-92d's stuck-mount-calls count (ADR-020's
/// bs-92d amendment): while suspended the tick does not call into the stuck rcd at all, and the suspended
/// window neither raises <c>rclone.mount-calls-stuck</c> nor asks for a restart, then or after the resume.
/// Written from the spec.
/// </summary>
/// <remarks>
/// Uses <see cref="StuckMountCallsRig"/> (fakes, a fake clock stepped one second at a time, a restarter that
/// starts nothing). The only host is an on-demand host that is not mounted, so the suspend itself makes no rc
/// call and every <c>mount/listmounts</c> in the log is the reconciliation's.
/// </remarks>
public sealed class StuckRcdWhileSuspendedSpecTests
{
    /// <summary>
    /// <b>Protects:</b> no <c>mount/listmounts</c> into a stuck rcd during a 15-minute suspended window (the
    /// bug report's ~30 calls), and bs-92d's rule that nothing counts, raises or restarts while suspended.
    /// <b>Catches:</b> the reconciliation tick still calling into the stuck rcd while suspended (bs-bx06); the
    /// window's timeouts being counted, so the issue is raised or a restart requested during the suspend
    /// (Invariant I8) or straight after the resume.
    /// </summary>
    [Fact]
    public async Task A_stuck_rcd_gets_no_listmounts_while_suspended_and_the_window_raises_nothing()
    {
        var rig = new StuckMountCallsRig(HostFixtures.OnDemand("od", drive: "Q:"));
        await rig.StartAsync();

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(2);                       // two counted timeouts: one short of the threshold
        Assert.Equal(2, rig.Rclone.ListMountsLog.Count(e => e.Outcome == ListMountsMode.Timeout));
        await rig.StepAsync(TimeSpan.FromSeconds(5));
        await rig.RunAsync(() => rig.Supervisor.SuspendAsync());
        var suspendedAt = rig.Now;

        await rig.StepAsync(TimeSpan.FromMinutes(15));

        var during = rig.Rclone.ListMountsLog.Where(e => e.At > suspendedAt).ToList();
        Assert.True(during.Count == 0,
            $"{during.Count} mount/listmounts call(s) into the stuck rcd while suspended, at " +
            string.Join(", ", during.Select(e => rig.Describe(e.At))));
        rig.AssertRequests(0, "while suspended");
        Assert.False(rig.IssueEverReported, "rclone.mount-calls-stuck raised while suspended");

        // Woken; rcd has recovered. Nothing from the window may surface now.
        rig.Rclone.Mode = ListMountsMode.Answer;
        await rig.RunAsync(() => rig.Supervisor.ResumeAsync());
        await rig.StepAsync(StuckMountCallsRig.Tick * 2);

        rig.AssertRequests(0, "after the resume");
        Assert.False(rig.IssueEverReported, "rclone.mount-calls-stuck raised after the resume");
        Assert.Contains(rig.Rclone.ListMountsLog, e => e.At > suspendedAt && e.Outcome == ListMountsMode.Answer);
    }
}
