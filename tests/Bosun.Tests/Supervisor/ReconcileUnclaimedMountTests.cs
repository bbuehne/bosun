using System.Net.Http;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;
using Microsoft.Extensions.Logging;

namespace Bosun.Tests.Supervisor;

/// <summary>
/// bs-7nc: the reconciliation pass unmounts a <c>mount/listmounts</c> entry whose mount point NO host claims
/// (neither in its <c>Config</c> nor in the <c>PendingConfig</c> a drain is holding). Before, the loop walked
/// configured hosts only and just the startup pass cleared an unclaimed mount, with no retry. The unmount is
/// the existing orphan branch aimed at a letter: no state changes, and only the supervisor makes the call.
/// </summary>
public sealed class ReconcileUnclaimedMountTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30); // ReconciliationInterval

    private static SupervisorHarness Harness() =>
        new(HostFixtures.Build(HostFixtures.Global(), HostFixtures.Persistent("prod", drive: "P:")));

    [Fact]
    public async Task A_mount_no_host_claims_is_unmounted_by_the_next_reconciliation_and_logged()
    {
        var harness = Harness();
        await harness.StartAsync();
        harness.Rclone.SeedExistingMount("Z:", "elsewhere:/stuff");

        await harness.AdvanceAsync(Tick);

        Assert.Equal(["Z:"], harness.Rclone.UnmountCalls);
        Assert.DoesNotContain(await harness.Rclone.ListMountsAsync(CancellationToken.None), m => m.MountPoint == "Z:");
        var entry = Assert.Single(harness.Log.Entries, e => e.Message.Contains("no configured host claims"));
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("Z:", entry.Message);
        Assert.Contains("elsewhere:/stuff", entry.Message);

        // The claimed mount is untouched, and no host changed state.
        Assert.Equal(MountState.Mounted, harness.Snapshot("prod").State);
    }

    [Fact]
    public async Task A_failed_unmount_of_an_unclaimed_mount_is_retried_by_the_next_tick()
    {
        var harness = Harness();
        await harness.StartAsync();
        harness.Rclone.SeedExistingMount("Z:", "elsewhere:/stuff");
        harness.Rclone.ConfirmUnmountAfterCall("Z:", callNumber: 2);

        await harness.AdvanceAsync(Tick);
        Assert.Equal(1, harness.Rclone.UnmountCallCountFor("Z:"));
        Assert.Contains(await harness.Rclone.ListMountsAsync(CancellationToken.None), m => m.MountPoint == "Z:");

        await harness.AdvanceAsync(Tick);
        Assert.Equal(2, harness.Rclone.UnmountCallCountFor("Z:"));
        Assert.DoesNotContain(await harness.Rclone.ListMountsAsync(CancellationToken.None), m => m.MountPoint == "Z:");

        await harness.AdvanceAsync(Tick);
        Assert.Equal(2, harness.Rclone.UnmountCallCountFor("Z:")); // nothing left to clear
    }

    [Fact]
    public async Task An_unmount_call_that_throws_does_not_stop_the_tick_or_the_loop()
    {
        var harness = Harness();
        await harness.StartAsync();
        harness.Rclone.SeedExistingMount("Z:", "elsewhere:/stuff");
        harness.Rclone.MakeUnmountThrow(new HttpRequestException("rcd refused"));

        await harness.AdvanceAsync(Tick);
        await harness.AdvanceAsync(Tick);

        Assert.Equal(2, harness.Rclone.UnmountCallCountFor("Z:")); // tried again on the next tick
        Assert.Contains(harness.Log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("unclaimed mount at Z:"));
        Assert.Equal(MountState.Mounted, harness.Snapshot("prod").State);
    }

    [Fact]
    public async Task A_letter_a_host_is_about_to_take_is_claimed_through_its_pending_config()
    {
        // prod is Mounted at P:. An edit moves it to R:; the drain of P: cannot confirm, so the new
        // definition waits in PendingConfig. A mount already at R: belongs to that pending definition and is
        // not an orphan; one at Z: is.
        var prod = HostFixtures.Persistent("prod", drive: "P:");
        var harness = new SupervisorHarness(HostFixtures.Build(HostFixtures.Global(), prod));
        await harness.StartAsync();
        harness.Rclone.ConfirmUnmountAfterCall("P:", int.MaxValue);
        var moved = prod with { Mount = prod.Mount with { Drive = "R:" } };
        await harness.RunAsync(() => harness.Supervisor.ConfigChangedAsync(
            HostFixtures.Build(HostFixtures.Global(), moved)));
        Assert.Equal(MountState.Draining, harness.Snapshot("prod").State);

        harness.Rclone.SeedExistingMount("R:", "prod:/srv/share");
        harness.Rclone.SeedExistingMount("Z:", "elsewhere:/stuff");

        await harness.AdvanceAsync(Tick);

        Assert.Equal(0, harness.Rclone.UnmountCallCountFor("R:"));
        Assert.Equal(1, harness.Rclone.UnmountCallCountFor("Z:"));
    }

    [Fact]
    public async Task Startup_adoption_still_owns_the_first_pass_and_reconciliation_adds_nothing_for_a_claimed_mount()
    {
        var harness = Harness();
        await harness.StartAsync();

        await harness.AdvanceAsync(Tick);
        await harness.AdvanceAsync(Tick);

        Assert.Empty(harness.Rclone.UnmountCalls);
        Assert.Equal(MountState.Mounted, harness.Snapshot("prod").State);
    }
}
