using Bosun.Configuration;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor.Bs7ncSpec;

/// <summary>
/// bs-7nc, decision 2 (ARCHITECTURE §4 "Reconciliation"): any <c>mount/listmounts</c> entry at a letter no
/// host claims (by its current Config or its PendingConfig) is unmounted, and retried on later ticks if that
/// unmount fails; claimed letters are untouched.
/// </summary>
/// <remarks>"Every supervisor tick" is not given a period in the spec; these tests allow a generous
/// two minutes for a tick to come round, which any sane period satisfies.</remarks>
public sealed class ReconcileUnclaimedSpecTests
{
    private static readonly TimeSpan TickWindow = TimeSpan.FromMinutes(2);

    private static BosunConfig Build(params HostConfig[] hosts) => HostFixtures.Build(HostFixtures.Global(), hosts);

    private static bool Listed(Bs7ncRig rig, string drive) =>
        rig.Rclone.ListMountsAsync(CancellationToken.None).Result
            .Any(m => string.Equals(m.MountPoint, drive, StringComparison.OrdinalIgnoreCase));

    /// <summary>Bug caught: only the startup pass clears unclaimed mounts, so one that appears later (a
    /// mount left behind by an edit, one made through rcd by other means) stays up for the session; or the
    /// clean-up reaching a claimed, live mount.</summary>
    [Fact]
    public async Task Unclaimed_mounts_that_appear_after_startup_are_unmounted_and_claimed_ones_are_not()
    {
        var rig = new Bs7ncRig(Build(HostFixtures.Persistent("alpha", drive: "P:"), HostFixtures.OnDemand("beta", drive: "Q:")));
        await rig.StartAsync();
        Assert.Equal(MountState.Mounted, rig.Snapshot("alpha").State);

        rig.Rclone.SeedExistingMount("Y:", "elsewhere:/a");
        rig.Rclone.SeedExistingMount("Z:", "elsewhere:/b");
        await rig.StepAsync(TickWindow);

        Assert.True(rig.Rclone.UnmountCallCountFor("Y:") >= 1);
        Assert.True(rig.Rclone.UnmountCallCountFor("Z:") >= 1);
        Assert.False(Listed(rig, "Y:"));
        Assert.False(Listed(rig, "Z:"));

        Assert.Equal(0, rig.Rclone.UnmountCallCountFor("P:"));
        Assert.Equal(0, rig.Rclone.UnmountCallCountFor("Q:"));
        Assert.Equal(MountState.Mounted, rig.Snapshot("alpha").State);
    }

    /// <summary>Bug caught: a single attempt that gives up when the unmount does not take, leaving the drive
    /// listed for the rest of the session.</summary>
    [Fact]
    public async Task An_unclaimed_mount_whose_unmount_does_not_take_is_tried_again_on_later_ticks()
    {
        var rig = new Bs7ncRig(Build(HostFixtures.Persistent("alpha", drive: "P:")));
        await rig.StartAsync();

        rig.Rclone.SeedExistingMount("Z:", "elsewhere:/b");
        rig.Rclone.ConfirmUnmountAfterCall("Z:", 3);

        var gone = await rig.StepUntilAsync(() => !Listed(rig, "Z:"), TimeSpan.FromMinutes(10));

        Assert.True(gone, $"Z: still listed after {rig.Rclone.UnmountCallCountFor("Z:")} unmount call(s)");
        Assert.True(rig.Rclone.UnmountCallCountFor("Z:") >= 3);
        Assert.Equal(MountState.Mounted, rig.Snapshot("alpha").State);
    }

    /// <summary>Bug caught: an unmount that throws escaping the tick (the loop dies, or later ticks stop),
    /// or the failure ending the retries.</summary>
    [Fact]
    public async Task An_unclaimed_mount_whose_unmount_throws_is_tried_again_and_the_supervisor_carries_on()
    {
        var rig = new Bs7ncRig(Build(HostFixtures.Persistent("alpha", drive: "P:")));
        await rig.StartAsync();

        rig.Rclone.SeedExistingMount("Z:", "elsewhere:/b");
        rig.Rclone.MakeUnmountThrow(new InvalidOperationException("rc call to 'mount/unmount' failed (test)"));
        await rig.StepAsync(TimeSpan.FromMinutes(5));

        Assert.True(rig.Rclone.UnmountCallCountFor("Z:") >= 2, $"{rig.Rclone.UnmountCallCountFor("Z:")} attempt(s) in 5 minutes");
        Assert.True(Listed(rig, "Z:"));

        rig.Rclone.StopThrowingFromUnmount();
        var gone = await rig.StepUntilAsync(() => !Listed(rig, "Z:"), TickWindow);

        Assert.True(gone);
        Assert.Equal(MountState.Mounted, rig.Snapshot("alpha").State);
    }

    /// <summary>The PendingConfig half of the claim. alpha (mounted at P:) is edited to R: and its drain at
    /// P: is stuck, so R: is claimed only by alpha's pending definition while the drain runs.
    /// Bug caught: claims taken from Config alone (unmounting a letter an in-flight edit is about to use), and
    /// the draining host's own letter being swept as unclaimed.</summary>
    [Fact]
    public async Task A_letter_claimed_only_by_a_pending_config_is_left_alone()
    {
        var alpha = HostFixtures.Persistent("alpha", drive: "P:");
        var rig = new Bs7ncRig(Build(alpha));
        await rig.StartAsync();

        rig.StickUnmount("P:");
        await rig.RunAsync(() => rig.Supervisor.ConfigChangedAsync(Build(alpha with { Mount = alpha.Mount with { Drive = "R:" } })));
        Assert.Equal(MountState.Draining, rig.Snapshot("alpha").State);
        rig.Rclone.SeedExistingMount("R:", "elsewhere:/r");

        await rig.StepAsync(TickWindow);

        Assert.Equal(0, rig.Rclone.UnmountCallCountFor("R:"));
        Assert.True(Listed(rig, "R:"));
        Assert.Equal(MountState.Draining, rig.Snapshot("alpha").State);
    }

    /// <summary>A swap edit between two mounted hosts runs many reconciliation ticks while both letters are
    /// claimed by one host's Config and the other's PendingConfig. Bug caught: reconciliation treating a
    /// letter in mid-handover as unclaimed and unmounting the new mount right after it is made.</summary>
    [Fact]
    public async Task Reconciliation_during_a_letter_swap_never_unmounts_a_freshly_made_mount()
    {
        var alpha = HostFixtures.Persistent("alpha", drive: "P:");
        var beta = HostFixtures.Persistent("beta", drive: "Q:");
        var rig = new Bs7ncRig(Build(alpha, beta));
        await rig.StartAsync();

        rig.StickUnmount("P:");
        await rig.RunAsync(() => rig.Supervisor.ConfigChangedAsync(Build(
            alpha with { Mount = alpha.Mount with { Drive = "Q:" } },
            beta with { Mount = beta.Mount with { Drive = "P:" } })));
        await rig.StepAsync(TimeSpan.FromMinutes(1));
        rig.UnstickUnmountOnNextCall("P:");
        await rig.StepUntilAsync(
            () => rig.Snapshot("alpha").State == MountState.Mounted && rig.Snapshot("beta").State == MountState.Mounted,
            TimeSpan.FromMinutes(1));

        var unmountsAtP = rig.Rclone.UnmountCallCountFor("P:");
        var unmountsAtQ = rig.Rclone.UnmountCallCountFor("Q:");
        await rig.StepAsync(TimeSpan.FromMinutes(5));

        Assert.Equal(MountState.Mounted, rig.Snapshot("alpha").State);
        Assert.Equal(MountState.Mounted, rig.Snapshot("beta").State);
        Assert.Equal(unmountsAtP, rig.Rclone.UnmountCallCountFor("P:"));
        Assert.Equal(unmountsAtQ, rig.Rclone.UnmountCallCountFor("Q:"));
        rig.AssertNoGuardViolations();
    }
}
