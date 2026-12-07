using Bosun.Configuration;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor.Independent.ReconcileWhileSuspended;

/// <summary>
/// What the bs-bx06 amendment relies on: "a drain still under way verifies against <c>mount/listmounts</c> on
/// its own timer". The skip is for the reconciliation tick only; a suspend drain whose unmount does not
/// confirm keeps verifying while suspended, never believes the drive gone while it is listed (§4 rule 4,
/// Invariant I2), and completes, still suspended, once the drive really goes. Written from the spec.
/// </summary>
/// <remarks>
/// These tests pass with or without the skip. They exist to catch an over-broad implementation of it (one
/// that stops every <c>mount/listmounts</c> while suspended), which would leave a suspend drain unable to
/// complete, or tempt a fix that completes it without verification.
/// </remarks>
public sealed class DrainStillVerifiesWhileSuspendedSpecTests
{
    private const string Drive = "P:";

    private static async Task<PreemptionHarness> SuspendedWithAStuckDrainAsync()
    {
        var h = new PreemptionHarness(HostFixtures.Build(
            HostFixtures.Global(suspendUnmountTimeoutSeconds: 3), HostFixtures.Persistent("prod", drive: Drive)));
        await h.StartAsync();
        Assert.Equal(MountState.Mounted, h.State("prod"));

        h.RcloneFake.ConfirmUnmountAfterCall(Drive, int.MaxValue);
        await h.SuspendAsync();
        Assert.Equal(MountState.Draining, h.State("prod"));
        return h;
    }

    private static async Task<bool> ListedAsync(PreemptionHarness h, string drive) =>
        (await h.RcloneFake.ListMountsAsync(CancellationToken.None))
            .Any(m => string.Equals(m.MountPoint, drive, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// <b>Protects:</b> §4 rule 4 during the suspended window: a suspend drain whose unmount never confirms
    /// keeps checking <c>mount/listmounts</c> on its own timer, and the host stays <c>Draining</c> for as long
    /// as the drive is listed.
    /// <b>Catches:</b> a bs-bx06 skip implemented below the reconciliation tick (in <c>ReconcileAsync</c>, the
    /// rc client or a shared "suspended" gate on <c>mount/listmounts</c>), which silences the drain's own
    /// verification; and any path that marks the drive gone while it is still listed.
    /// </summary>
    [Fact]
    public async Task A_suspend_drain_that_does_not_confirm_keeps_verifying_and_stays_draining_while_suspended()
    {
        var h = await SuspendedWithAStuckDrainAsync();
        var listMounts = h.RcloneFake.ListMountsCallCount;
        var unmounts = h.RcloneFake.UnmountCallCountFor(Drive);

        for (var second = 0; second < 120; second++)
        {
            await h.AdvanceAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(MountState.Draining, h.State("prod"));
        }

        Assert.True(
            h.RcloneFake.ListMountsCallCount > listMounts,
            "the drain made no mount/listmounts call in two minutes while suspended: its verification was skipped too");
        Assert.True(h.RcloneFake.UnmountCallCountFor(Drive) > unmounts, "the drain stopped retrying its unmount while suspended");
        Assert.True(await ListedAsync(h, Drive), "test set-up: the drive should still be listed");
    }

    /// <summary>
    /// <b>Protects:</b> the same, to its end: when the drive finally goes, the drain itself sees it gone in
    /// <c>mount/listmounts</c> and completes to <c>Disabled</c> while the system is still suspended. With the
    /// reconciliation tick skipped, the drain's own verification is the only thing that can do this.
    /// <b>Catches:</b> a suspend drain that can only complete through the reconciliation (so it stays
    /// <c>Draining</c> until resume), and one that completes before the drive has really gone.
    /// </summary>
    [Fact]
    public async Task A_suspend_drain_completes_while_suspended_once_listmounts_no_longer_lists_the_drive()
    {
        var h = await SuspendedWithAStuckDrainAsync();
        for (var second = 0; second < 30; second++)
        {
            await h.AdvanceAsync(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(MountState.Draining, h.State("prod"));
        Assert.True(await ListedAsync(h, Drive));

        // rcd now honours the next unmount.
        h.RcloneFake.ConfirmUnmountAfterCall(Drive, h.RcloneFake.UnmountCallCountFor(Drive) + 1);
        for (var second = 0; second < 60 && h.State("prod") == MountState.Draining; second++)
        {
            await h.AdvanceAsync(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(MountState.Disabled, h.State("prod"));
        Assert.False(await ListedAsync(h, Drive));
    }
}
