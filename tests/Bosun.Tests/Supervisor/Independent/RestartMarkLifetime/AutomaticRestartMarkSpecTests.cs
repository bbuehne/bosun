using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Independent.StuckMountCalls;
using Bosun.Tests.Supervisor.Support;
using static Bosun.Tests.Supervisor.Independent.RestartMarkLifetime.RestartMarkSupport;

namespace Bosun.Tests.Supervisor.Independent.RestartMarkLifetime;

/// <summary>
/// bs-zhj1, Bosun's own automatic restarts (ADR-020's bs-7nc and bs-92d amendments: "the restart is marked as
/// Bosun's own first"). The mark is held for the whole restart with no time limit, closed when the restart
/// returns however it ended, then expires 2 minutes later or at the first completed post-restart
/// reconciliation, whichever is first (ARCHITECTURE "Tray notifications"; <c>IMountSupervisor</c>'s
/// <c>NoteUserRequestedRcloneRestart</c> and <c>NoteRcloneRestartFinished</c>).
/// </summary>
/// <remarks>
/// Written from the spec by the test author, independently of the implementer's tests. A real
/// <see cref="MountSupervisor"/> on the bs-92d rig's fakes (<see cref="StuckMountCallsRig"/>) and a fake clock:
/// the restart is triggered by the supervisor's own logic, not by calling the mark methods directly. The rig's
/// pump waits for a restart that is not held to finish, so "the restart returned" happens at a known clock.
/// No real rclone, process, drive letter or <c>%LOCALAPPDATA%</c> path is touched.
/// </remarks>
public sealed class AutomaticRestartMarkSpecTests
{
    private static StuckMountCallsRig PersistentOnly() => new(HostFixtures.Persistent("prod", drive: "P:"));

    /// <summary>A persistent host that stays mounted, and an on-demand host whose drain will stick (bs-7nc).</summary>
    private static StuckMountCallsRig WithStuckDrainHost() =>
        new(HostFixtures.Persistent("prod", drive: "P:"), HostFixtures.OnDemand("od", drive: "Q:"));

    private static async Task StartWithProdMountedAsync(StuckMountCallsRig rig)
    {
        await rig.StartAsync();
        Assert.Equal(MountState.Mounted, rig.State("prod"));
    }

    /// <summary>bs-92d: three consecutive listmounts timeouts request one automatic restart. Afterwards rcd
    /// refuses connections, as it does while it is being restarted.</summary>
    private static async Task TriggerStuckMountCallsRestartAsync(StuckMountCallsRig rig)
    {
        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(3);
        rig.AssertRequests(1, "bs-92d threshold");
        rig.Rclone.Mode = ListMountsMode.ConnectionRefused;
    }

    /// <summary>bs-7nc: mounts the on-demand host, makes its unmount never confirm, starts the user's unmount and
    /// steps until the stuck-drain restart is requested (2 minutes after the forced unmount).</summary>
    private static async Task TriggerStuckDrainRestartAsync(StuckMountCallsRig rig)
    {
        await rig.RunAsync(() => rig.Supervisor.RequestMountAsync("od"));
        Assert.Equal(MountState.Mounted, rig.State("od"));
        rig.StickUnmount("Q:");
        await rig.UnmountAndWaitForEscalationAsync("od", "Q:");
        Assert.True(
            await rig.StepUntilAsync(() => rig.Requests.Count == 1, TimeSpan.FromMinutes(3)),
            "the stuck drain never requested its restart");
        rig.AssertRequests(1, "bs-7nc stuck drain");
    }

    /// <summary>Holds a bs-92d restart open for longer than the lifetime with rcd unreachable, lets rcd answer
    /// again with P: still listed, then lets the restart return. Returns the clock at which it returned.</summary>
    private static async Task<DateTimeOffset> RunSlowStuckMountCallsRestartAsync(StuckMountCallsRig rig)
    {
        var gate = rig.Restarter.HoldNextCall();
        await TriggerStuckMountCallsRestartAsync(rig);
        await rig.StepAsync(Lifetime + TimeSpan.FromMinutes(1));
        rig.Rclone.Mode = ListMountsMode.Answer;
        await rig.StepAsync(StuckMountCallsRig.Tick); // a tick answers with P: still there: nothing to drain
        Assert.Empty(DrainsFromMounted(rig.Supervisor, "prod"));
        Assert.False(gate.Task.IsCompleted);

        gate.SetResult(true);
        await rig.SettleRestartAsync();
        return rig.Now;
    }

    private static async Task LoseProdAndReconcileAfterRestartAsync(StuckMountCallsRig rig)
    {
        rig.Inner.SimulateMountLost("P:");
        await rig.RunAsync(() => rig.Supervisor.OnRcloneRestartedAsync());
    }

    /// <summary><b>Protects:</b> bs-zhj1 on the bs-92d path: the mark is held for the whole of Bosun's own
    /// restart, with no time limit while it runs. <b>Catches:</b> the mark's expiry counted from the request
    /// (the original bug): a restart that keeps rcd unreachable for 3 minutes reports the drive it dropped as an
    /// unexpected unmount when rcd finally answers.</summary>
    [Fact]
    public async Task A_stuck_mount_calls_restart_that_runs_past_the_lifetime_still_drops_the_drive_silently()
    {
        var rig = PersistentOnly();
        await StartWithProdMountedAsync(rig);
        var gate = rig.Restarter.HoldNextCall();
        await TriggerStuckMountCallsRestartAsync(rig);

        await rig.StepAsync(Lifetime + TimeSpan.FromMinutes(1)); // rcd down for 3 minutes; the restart is still running
        Assert.False(gate.Task.IsCompleted);
        rig.Rclone.Mode = ListMountsMode.Answer;
        await LoseProdAndReconcileAfterRestartAsync(rig); // the healthy report: a fresh rcd lists nothing

        AssertSilentRepair(Assert.Single(DrainsFromMounted(rig.Supervisor, "prod")), "drive dropped by a slow automatic restart");
        gate.SetResult(true);
        await rig.SettleRestartAsync();
    }

    /// <summary><b>Protects:</b> bs-zhj1 on the bs-7nc path: the stuck-drain restart holds the mark for as long
    /// as it runs. <b>Catches:</b> the stuck-drain trigger still opening the old fixed-from-request mark (or a
    /// mark of its own with a time limit), so the other mounted drive that the slow restart drops toasts.</summary>
    [Fact]
    public async Task A_stuck_drain_restart_that_runs_past_the_lifetime_still_drops_the_other_drive_silently()
    {
        var rig = WithStuckDrainHost();
        await StartWithProdMountedAsync(rig);
        var gate = rig.Restarter.HoldNextCall();
        await TriggerStuckDrainRestartAsync(rig);

        await rig.StepAsync(Lifetime + TimeSpan.FromMinutes(1));
        Assert.False(gate.Task.IsCompleted);
        rig.Inner.SimulateMountLost("Q:"); // the fresh rcd lists neither drive
        await LoseProdAndReconcileAfterRestartAsync(rig);

        AssertSilentRepair(Assert.Single(DrainsFromMounted(rig.Supervisor, "prod")), "drive dropped by a slow stuck-drain restart");
        gate.SetResult(true);
        await rig.SettleRestartAsync();
    }

    /// <summary><b>Protects:</b> the lifetime is counted from when the automatic restart RETURNED. <b>Catches:</b>
    /// the expiry anchored at the request (or anywhere earlier than the return): one tick before the lifetime
    /// after the return, a drive lost would already toast.</summary>
    [Fact]
    public async Task The_mark_of_a_returned_automatic_restart_is_still_held_one_tick_before_the_lifetime()
    {
        var rig = PersistentOnly();
        await StartWithProdMountedAsync(rig);
        var returnedAt = await RunSlowStuckMountCallsRestartAsync(rig);

        await rig.StepAsync(Lifetime - TimeSpan.FromSeconds(1));
        rig.Time.Advance(TimeSpan.FromSeconds(1) - OneTick);
        await rig.PumpAsync();
        Assert.Equal(returnedAt + Lifetime - OneTick, rig.Now);
        Assert.Empty(DrainsFromMounted(rig.Supervisor, "prod"));
        await LoseProdAndReconcileAfterRestartAsync(rig);

        AssertSilentRepair(Assert.Single(DrainsFromMounted(rig.Supervisor, "prod")), "inside the lifetime after the restart returned");
    }

    /// <summary><b>Protects:</b> the mark is closed when the automatic restart returns, and expires the lifetime
    /// later, so it can never mute a later crash. <b>Catches:</b> the automatic path never calling the finish
    /// (the mark stays open forever, and every later rcd crash is silent); or an expiry anchored later than the
    /// return.</summary>
    [Fact]
    public async Task The_mark_of_a_returned_automatic_restart_is_gone_one_tick_after_the_lifetime()
    {
        var rig = PersistentOnly();
        await StartWithProdMountedAsync(rig);
        var returnedAt = await RunSlowStuckMountCallsRestartAsync(rig);

        await rig.StepAsync(Lifetime);
        rig.Time.Advance(OneTick);
        await rig.PumpAsync();
        Assert.Equal(returnedAt + Lifetime + OneTick, rig.Now);
        Assert.Empty(DrainsFromMounted(rig.Supervisor, "prod"));
        await LoseProdAndReconcileAfterRestartAsync(rig); // a later, unrelated rcd crash

        AssertToastingAutomatic(Assert.Single(DrainsFromMounted(rig.Supervisor, "prod")), "crash after the mark expired");
    }

    /// <summary><b>Protects:</b> the healthy report's reconciliation consumes the mark, and the restart returning
    /// afterwards does not reopen it (the order a real restart produces: Healthy fires before
    /// <c>RestartAsync</c> returns). <b>Catches:</b> the finish restarting the expiry on a mark that was already
    /// consumed, so a real crash in the 2 minutes after a successful automatic restart is silent.</summary>
    [Fact]
    public async Task An_automatic_restart_returning_after_its_reconciliation_does_not_reopen_the_mark()
    {
        var rig = PersistentOnly();
        await StartWithProdMountedAsync(rig);
        var gate = rig.Restarter.HoldNextCall();
        await TriggerStuckMountCallsRestartAsync(rig);
        await rig.StepAsync(Lifetime + TimeSpan.FromMinutes(1));
        rig.Rclone.Mode = ListMountsMode.Answer;
        await LoseProdAndReconcileAfterRestartAsync(rig); // consumes the mark
        AssertSilentRepair(Assert.Single(DrainsFromMounted(rig.Supervisor, "prod")), "the restart's own drop");
        Assert.True(
            await rig.StepUntilAsync(() => rig.State("prod") == MountState.Mounted, TimeSpan.FromSeconds(60)),
            "the persistent host did not remount after the restart");

        gate.SetResult(true);
        await rig.SettleRestartAsync();
        await LoseProdAndReconcileAfterRestartAsync(rig); // a real crash, moments after the restart returned

        var drains = DrainsFromMounted(rig.Supervisor, "prod");
        Assert.Equal(2, drains.Count);
        AssertToastingAutomatic(drains[1], "a crash after the mark was consumed");
    }

    /// <summary><b>Protects:</b> an automatic restart that returns "not healthy" still closes the mark.
    /// <b>Catches:</b> the finish called only on the healthy branch, so a restart that never became healthy
    /// leaves the mark open and mutes every later crash.</summary>
    [Fact]
    public async Task An_automatic_restart_that_returns_not_healthy_still_closes_the_mark()
    {
        var rig = PersistentOnly();
        await StartWithProdMountedAsync(rig);
        rig.Restarter.NextCallReturns(false);
        await TriggerStuckMountCallsRestartAsync(rig); // returns at once; the rig waited for it
        rig.Rclone.Mode = ListMountsMode.Answer;

        await rig.StepAsync(Lifetime + TimeSpan.FromSeconds(1));
        Assert.Empty(DrainsFromMounted(rig.Supervisor, "prod"));
        await LoseProdAndReconcileAfterRestartAsync(rig);

        AssertToastingAutomatic(Assert.Single(DrainsFromMounted(rig.Supervisor, "prod")), "crash after an unhealthy restart's lifetime");
    }

    /// <summary><b>Protects:</b> an automatic restart that THROWS still closes the mark (the close is in a
    /// <c>finally</c>). <b>Catches:</b> the finish skipped by the exception, so a failed stuck-drain restart
    /// leaves the mark open forever and a later rcd crash on another drive is silent.</summary>
    [Fact]
    public async Task An_automatic_restart_that_throws_still_closes_the_mark()
    {
        var rig = WithStuckDrainHost();
        await StartWithProdMountedAsync(rig);
        rig.Restarter.NextCallThrows(new InvalidOperationException("rclone could not be restarted"));
        await TriggerStuckDrainRestartAsync(rig); // threw at once; the rig waited for it

        await rig.StepAsync(Lifetime + TimeSpan.FromSeconds(1));
        Assert.Empty(DrainsFromMounted(rig.Supervisor, "prod"));
        await LoseProdAndReconcileAfterRestartAsync(rig);

        AssertToastingAutomatic(Assert.Single(DrainsFromMounted(rig.Supervisor, "prod")), "crash after a failed restart's lifetime");
    }
}
