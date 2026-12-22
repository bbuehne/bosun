using Bosun.Configuration;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor;

/// <summary>
/// bs-745r: "Unmount all and re-probe" is a command on the supervisor's channel. A caller that has given up on it
/// (the repair's time limit, a closed window) has been told it did not finish; the command it queued must not run
/// afterwards, or go on to a further host. The work already done stays done, as when a suspend stops the repair.
/// </summary>
public sealed class RepairAllCancellationTests
{
    private static BosunConfig Config() => HostFixtures.Build(
        HostFixtures.Global(suspendUnmountTimeoutSeconds: 3),
        HostFixtures.Persistent("a", drive: "P:"),
        HostFixtures.Persistent("b", drive: "Q:"));

    /// <summary>
    /// <b>Protects:</b> a command whose caller gave up while it was still queued does not run: no drive is unmounted
    /// for a click the user was told had failed. <b>Catches:</b> a queued command that ignores its caller's token
    /// because the supervisor's own is the one it is given.
    /// </summary>
    [Fact]
    public async Task A_repair_whose_caller_gave_up_while_it_was_queued_does_not_run()
    {
        var h = new PreemptionHarness(Config());
        await h.StartAsync();
        using var cancel = new CancellationTokenSource();

        var repair = h.Supervisor.RepairAllAsync(cancel.Token);
        await cancel.CancelAsync();
        await h.Pump();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repair.WaitAsync(PreemptionHarness.Guard));
        Assert.Empty(h.RcloneFake.UnmountCalls);
        Assert.Equal(MountState.Mounted, h.State("a"));
        Assert.Equal(MountState.Mounted, h.State("b"));
    }

    /// <summary>
    /// <b>Protects:</b> the same once the repair has begun: it stops before the next host. The first host's drain is
    /// held open and the caller gives up meanwhile; the first host finishes what it was doing and is re-enabled by its own
    /// drain, the second is left as it was. <b>Catches:</b> a repair that goes on draining after the caller was told it
    /// had timed out.
    /// </summary>
    [Fact]
    public async Task A_repair_stops_before_the_next_host_when_its_caller_gives_up()
    {
        var h = new PreemptionHarness(Config());
        await h.StartAsync();
        var held = h.Rclone.HoldNextUnmount();
        using var cancel = new CancellationTokenSource();

        var repair = h.Supervisor.RepairAllAsync(cancel.Token);
        var pump = h.Pump();
        await held.Entered.WaitAsync(PreemptionHarness.Guard);
        await cancel.CancelAsync();
        held.Release();
        await pump;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repair.WaitAsync(PreemptionHarness.Guard));
        Assert.Equal(1, h.RcloneFake.UnmountCallCountFor("P:"));
        Assert.Equal(0, h.RcloneFake.UnmountCallCountFor("Q:"));
        Assert.Equal(MountState.Mounted, h.State("b"));
        Assert.Equal(MountState.Mounted, h.State("a")); // drained, re-enabled by its own drain, and mounted again behind its probes
    }

    /// <summary>
    /// <b>Protects:</b> the ordinary repair is unchanged: with a token that is never cancelled, every mounted host is
    /// drained and comes back. <b>Catches:</b> a check that cancels too eagerly.
    /// </summary>
    [Fact]
    public async Task A_repair_whose_caller_waits_drains_every_host_and_they_come_back()
    {
        var h = new PreemptionHarness(Config());
        await h.StartAsync();
        using var cancel = new CancellationTokenSource();

        await h.RunAsync(() => h.Supervisor.RepairAllAsync(cancel.Token));

        Assert.Equal(1, h.RcloneFake.UnmountCallCountFor("P:"));
        Assert.Equal(1, h.RcloneFake.UnmountCallCountFor("Q:"));
        Assert.Equal(MountState.Mounted, h.State("a"));
        Assert.Equal(MountState.Mounted, h.State("b"));
    }
}
