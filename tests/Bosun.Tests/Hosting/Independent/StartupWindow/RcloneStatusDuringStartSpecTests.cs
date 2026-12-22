using Bosun.Supervisor;
using static Bosun.Tests.Hosting.Independent.StartupWindow.HostSpec;

namespace Bosun.Tests.Hosting.Independent.StartupWindow;

/// <summary>
/// bs-k4yc, requirement 2: rclone changing status while the supervisor's start is running. Whatever the
/// order and number of changes, the gate, the remotes and the banner end up matching the latest status,
/// and each rcd that came up is provisioned once.
/// </summary>
public sealed class RcloneStatusDuringStartSpecTests
{
    private static readonly HostSpec[] Hosts =
        [Persistent("nas", "P:"), Persistent("media", "Q:"), OnDemand("scratch", "S:"), Persistent("archive", "R:")];

    public static TheoryData<string, bool, string> PointsAndStatusChanges()
    {
        var data = new TheoryData<string, bool, string>();
        foreach (var point in new[] { "list", "shallow:nas", "shallow:media" })
        {
            foreach (var changes in new[] { "r", "f", "m", "c", "rr", "rf", "fh", "fr", "ch", "chc", "fxh", "mr", "fm", "rfrf", "frfr", "cxxh" })
            {
                data.Add(point, false, changes);
            }

            foreach (var changes in new[] { "h", "x", "xh", "r", "f", "m", "hf", "hr", "hc", "hch", "xxhr" })
            {
                data.Add(point, true, changes);
            }
        }

        return data;
    }

    /// <param name="point">Where the start is held.</param>
    /// <param name="rcloneDownAtStart">rclone's first launch fails.</param>
    /// <param name="changes">r restarted, f restarted but the launch fails, m restarted but rclone.exe is
    /// gone, c rcd crashes, h rclone's own retry brings it up, x that retry fails.</param>
    [Theory]
    [MemberData(nameof(PointsAndStatusChanges))]
    public async Task The_end_state_matches_the_latest_status_and_each_rcd_is_provisioned_once(
        string point, bool rcloneDownAtStart, string changes)
    {
        await using var world = new StartupWorld(Hosts);
        world.Rclone.Launches = rcloneDownAtStart ? RcdLaunch.Fail : RcdLaunch.Succeed;
        var hold = await world.StartHeldAtAsync(point);

        foreach (var change in changes)
        {
            await ApplyAsync(world, change);

            // What the user is told, and the remotes, do not wait for the start (ADR-012 amendment, 1).
            await world.Orchestrator.WhenRcloneReconciledAsync().WaitAsync(StartupWorld.Guard);
            Assert.False(world.Start.IsCompleted);
            world.AssertUserIsTold(world.Rclone.Alive);
        }

        // A new rcd has no remotes, so one round for each rcd that came up is needed and a second is waste.
        var rcds = world.Tape.Of(Happened.RcdLaunched).Count;
        Assert.All(Hosts, h => Assert.Equal(rcds, world.Provisions(h.Key)));

        await world.FinishStartAsync(hold);
        world.AssertGate("nas", open: world.Rclone.Alive);

        // The gate changes behind the start (accepted: ADR-012 amendment, gap 1), so a host may have tried
        // to mount under the gate the start began with and be waiting out its retry.
        await world.SettleAsync();
        world.AssertMatchesLatestInputs();
        Assert.All(Hosts, h => Assert.Equal(rcds, world.Provisions(h.Key)));
    }

    [Fact]
    public async Task An_uneventful_start_provisions_each_remote_once()
    {
        await using var world = new StartupWorld(Hosts);
        var hold = await world.StartHeldAtAsync("shallow:media");
        await world.FinishStartAsync(hold);

        Assert.All(Hosts, h => Assert.Equal(1, world.Provisions(h.Key)));
        world.AssertMatchesLatestInputs();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Restarts_that_pile_up_behind_a_slow_round_of_provisioning_cost_one_more_round_together(int restarts)
    {
        await using var world = new StartupWorld(Hosts);
        world.Rclone.Launches = RcdLaunch.Fail;
        var hold = await world.StartHeldAtAsync("shallow:nas");
        var provisioning = world.Checkpoints.Arm("provision:media");
        await world.RetryRcloneAsync();
        await provisioning.Entered.WaitAsync(StartupWorld.Guard);

        for (var i = 0; i < restarts; i++)
        {
            await world.RestartRcloneAsync();
        }

        provisioning.Release();
        await world.Orchestrator.WhenRcloneReconciledAsync().WaitAsync(StartupWorld.Guard);
        Assert.All(Hosts, h => Assert.Equal(2, world.Provisions(h.Key)));
        world.AssertUserIsTold(healthy: true);

        await world.FinishStartAsync(hold);
        world.AssertMatchesLatestInputs();
    }

    [Fact]
    public async Task A_restart_during_the_first_provisioning_keeps_the_gate_shut_until_the_new_rcd_has_its_remotes()
    {
        // The remotes written so far went to the rcd that is gone. A host mounted on the strength of them
        // would fail its deep probe and be reported to the user as a failed mount.
        await using var world = new StartupWorld(Hosts);
        var provisioning = await world.StartWithProvisioningHeldAsync([.. Hosts.Select(h => h.Key)]);

        await world.RestartRcloneAsync();
        await world.FinishStartAsync(provisioning);

        world.AssertMatchesLatestInputs();
        Assert.DoesNotContain(world.Tape.Of(Happened.DeepProbe), e => !e.Ok);
        Assert.All(Hosts, h => Assert.Equal(2, world.Provisions(h.Key)));
    }

    [Fact]
    public async Task A_fault_during_the_first_provisioning_is_shown_and_mounts_nothing_until_the_recovery()
    {
        await using var world = new StartupWorld(Hosts);
        var provisioning = await world.StartWithProvisioningHeldAsync([.. Hosts.Select(h => h.Key)]);

        await world.RestartRcloneAsync(RcdLaunch.Fail);
        await world.FinishStartAsync(provisioning);

        world.AssertMatchesLatestInputs();
        Assert.Empty(world.Tape.Of(Happened.MountSent));
        Assert.All(Hosts, h => Assert.Equal(MountState.Ready, world.State(h.Key)));

        await world.RetryRcloneAsync();
        await world.QuiesceAsync();
        world.AssertMatchesLatestInputs();
        Assert.Equal(["P:", "Q:", "R:"], world.DrivesUp());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_fault_after_the_first_host_mounted_takes_its_drive_down_and_mounts_nothing_until_the_recovery(bool mounted)
    {
        // nas is confirmed at once and does not wait for the slow remotes (ADR-012's amendment of bs-dh6n), so
        // the fault can find it mounted, or with its mount/mount still out.
        await using var world = new StartupWorld(Hosts);
        var nas = world.Checkpoints.Arm("mount:nas");
        var provisioning = await world.StartWithProvisioningHeldAsync("media", "scratch", "archive");
        await world.ReachAsync(nas);
        if (mounted)
        {
            await world.FinishStartAsync(nas);
            Assert.Equal(["P:"], world.DrivesUp());
        }

        await world.RestartRcloneAsync(RcdLaunch.Fail);
        await world.FinishStartAsync([nas, .. provisioning]);
        await world.SettleAsync();

        world.AssertMatchesLatestInputs();
        Assert.Equal(["nas"], world.Tape.Of(Happened.MountSent).Select(e => e.Host));
        Assert.DoesNotContain(Hosts, h => world.State(h.Key) is MountState.Mounted or MountState.Mounting);

        await world.RetryRcloneAsync();
        await world.SettleAsync();
        world.AssertMatchesLatestInputs();
        Assert.Equal(["P:", "Q:", "R:"], world.DrivesUp());
        Assert.Equal(2, world.Tape.Of(Happened.MountSent, "nas").Count);
    }

    private static Task ApplyAsync(StartupWorld world, char change) => change switch
    {
        'r' => world.RestartRcloneAsync(),
        'f' => world.RestartRcloneAsync(RcdLaunch.Fail),
        'm' => world.RestartRcloneAsync(RcdLaunch.ExecutableMissing),
        'c' => world.CrashRcloneAsync(),
        'h' => world.RetryRcloneAsync(),
        'x' => world.RetryRcloneAsync(RcdLaunch.Fail),
        _ => throw new ArgumentOutOfRangeException(nameof(change)),
    };
}
