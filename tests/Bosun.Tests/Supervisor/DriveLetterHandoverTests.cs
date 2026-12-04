using Bosun.Configuration;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor;

/// <summary>
/// bs-7nc: a host that is <c>Ready</c> must not mount at a drive letter another host is still
/// <c>Draining</c>. A drain retries its unmount by letter alone and checks <c>listmounts</c> by letter alone,
/// so the new mount could be unmounted by the old host's retry. The guard refuses and leaves the host
/// <c>Ready</c> (no new transition); the drain's completion retries a persistent host, and an on-demand mount
/// request is refused with the reason. The state of the race: alpha moves from Q: to R: while beta takes Q:.
/// </summary>
public sealed class DriveLetterHandoverTests
{
    /// <summary>alpha is mounted at Q:, then an edit moves it to R: and adds beta at Q:. alpha's unmount
    /// never confirms, so alpha stays Draining at Q: with R: pending.</summary>
    private static async Task<SupervisorHarness> HandoverAsync(MountMode betaMode)
    {
        var alpha = HostFixtures.Persistent("alpha", drive: "Q:");
        var harness = new SupervisorHarness(HostFixtures.Build(HostFixtures.Global(), alpha));
        await harness.StartAsync();
        Assert.Equal(MountState.Mounted, harness.Snapshot("alpha").State);

        harness.Rclone.ConfirmUnmountAfterCall("Q:", int.MaxValue);
        var alphaMoved = alpha with { Mount = alpha.Mount with { Drive = "R:" } };
        var beta = betaMode == MountMode.Persistent
            ? HostFixtures.Persistent("beta", drive: "Q:")
            : HostFixtures.OnDemand("beta", drive: "Q:");

        await harness.RunAsync(() => harness.Supervisor.ConfigChangedAsync(
            HostFixtures.Build(HostFixtures.Global(), alphaMoved, beta)));

        Assert.Equal(MountState.Draining, harness.Snapshot("alpha").State);
        return harness;
    }

    private static int MountsAt(SupervisorHarness harness, string drive) =>
        harness.Rclone.MountCalls.Count(c => c.MountPoint == drive);

    [Fact]
    public async Task A_persistent_host_is_not_mounted_while_another_host_drains_its_letter_and_stays_Ready()
    {
        var harness = await HandoverAsync(MountMode.Persistent);

        Assert.Equal(MountState.Ready, harness.Snapshot("beta").State);
        Assert.Equal(1, MountsAt(harness, "Q:")); // alpha's original; none for beta

        // Nothing moves it while the drain is stuck, however many retries pass.
        for (var i = 0; i < 6; i++)
        {
            await harness.AdvanceAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(MountState.Ready, harness.Snapshot("beta").State);
        Assert.Equal(1, MountsAt(harness, "Q:"));

        // The guard is not a transition: beta never entered Mounting.
        Assert.DoesNotContain(
            harness.Supervisor.GetTransitionHistory(), e => e.HostKey == "beta" && e.To == MountState.Mounting);
    }

    [Fact]
    public async Task The_held_host_mounts_once_the_drain_is_confirmed_and_only_then()
    {
        var harness = await HandoverAsync(MountMode.Persistent);

        // rcd lets go: listmounts no longer shows Q:. alpha's next retry confirms its drain.
        harness.Rclone.SimulateMountLost("Q:");
        var unmountsBefore = harness.Rclone.UnmountCallCountFor("Q:");
        await harness.AdvanceAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(MountState.Mounted, harness.Snapshot("beta").State);
        Assert.Equal(2, MountsAt(harness, "Q:"));
        Assert.Equal("R:", harness.Snapshot("alpha").Drive); // alpha took the new letter, and mounted there
        Assert.Equal(MountState.Mounted, harness.Snapshot("alpha").State);

        // alpha's drain made its last unmount call BEFORE beta's mount, and never another after it.
        Assert.Equal(unmountsBefore + 1, harness.Rclone.UnmountCallCountFor("Q:"));
        Assert.Single(harness.Rclone.MountCalls, c => c.MountPoint == "Q:" && c.Fs.Contains("beta"));
    }

    [Fact]
    public async Task An_on_demand_mount_request_is_refused_with_the_reason_while_the_letter_drains()
    {
        var harness = await HandoverAsync(MountMode.OnDemand);

        var refused = await Assert.ThrowsAsync<MountRequestRefusedException>(
            () => harness.RunAsync(() => harness.Supervisor.RequestMountAsync("beta")));

        Assert.Contains("Q:", refused.Reason);
        Assert.Contains("alpha", refused.Reason);
        Assert.Equal(1, MountsAt(harness, "Q:"));

        // Once the letter is free the same click works.
        harness.Rclone.SimulateMountLost("Q:");
        await harness.AdvanceAsync(TimeSpan.FromSeconds(5));
        await harness.RunAsync(() => harness.Supervisor.RequestMountAsync("beta"));
        Assert.Equal(MountState.Mounted, harness.Snapshot("beta").State);
    }

    [Fact]
    public async Task A_host_is_not_held_by_its_own_drain_or_by_a_drain_at_another_letter()
    {
        // alpha drains at Q: while beta wants R:, a different letter: no hold. (A host's own drain is the
        // same case seen from the other side: the guard excludes the host itself.)
        var alpha = HostFixtures.Persistent("alpha", drive: "Q:");
        var beta = HostFixtures.Persistent("beta", drive: "R:");
        var harness = new SupervisorHarness(HostFixtures.Build(HostFixtures.Global(), alpha, beta));
        await harness.StartAsync();
        harness.Rclone.ConfirmUnmountAfterCall("Q:", int.MaxValue);
        await harness.RunAsync(() => harness.Supervisor.RequestUnmountAsync("alpha"));
        Assert.Equal(MountState.Draining, harness.Snapshot("alpha").State);

        await harness.RunAsync(() => harness.Supervisor.RequestUnmountAsync("beta"));
        harness.Rclone.SimulateMountLost("R:");
        await harness.AdvanceAsync(TimeSpan.FromSeconds(5));
        await harness.RunAsync(() => harness.Supervisor.RequestMountAsync("beta"));

        Assert.Equal(MountState.Mounted, harness.Snapshot("beta").State);
    }
}
