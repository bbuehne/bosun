using Bosun.Supervisor;
using static Bosun.Tests.Hosting.Independent.StartupWindow.HostSpec;

namespace Bosun.Tests.Hosting.Independent.StartupWindow;

/// <summary>
/// The shortest forms of two sequences the random test meets (<see cref="RandomEventSequenceSpecTests"/>), as
/// rules of their own.
/// </summary>
public sealed class RemovedWhileRcloneIsDownSpecTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_host_removed_while_rclone_is_down_is_kept_as_draining_until_its_drive_is_confirmed_gone(bool alreadyDraining)
    {
        // Rule 4: never believe a drive is gone when it is not. A dead rcd confirms nothing, so the host may
        // neither be dropped at once nor stay after the next rcd has answered.
        await using var world = new StartupWorld(Persistent("nas", "P:"), Persistent("media", "Q:"));
        world.BeginStart();
        await world.FinishStartAsync();
        await world.SettleAsync();
        Assert.Equal(["P:", "Q:"], world.DrivesUp());

        await world.CrashRcloneAsync();
        if (alreadyDraining)
        {
            // Long enough for the checks of a mounted drive to fail and take it down.
            await world.SettleAsync();
            Assert.Equal(MountState.Draining, world.State("media"));
        }

        world.Publish(Persistent("nas", "P:"));
        await world.SettleAsync();
        Assert.Equal(MountState.Draining, world.State("media"));

        await world.RetryRcloneAsync();
        await world.SettleAsync();
        Assert.Equal(["nas"], world.Supervisor.GetSnapshot().Select(s => s.HostKey));
        world.AssertMatchesLatestInputs();
    }

    [Theory]
    [InlineData("shallow:nas")]
    [InlineData("deep:nas")]
    public async Task A_host_moved_while_the_start_is_at_it_is_not_mounted_until_it_can_be_the_new_machine(string point)
    {
        // Rule 1a at both checks. The start holds the old definition; the remote already leads to the new machine.
        await using var world = new StartupWorld(Persistent("nas", "P:"), Persistent("media", "Q:"));
        var hold = await world.StartHeldAtAsync(point);
        world.Publish(Persistent("nas", "P:") with { Site = "b" }, Persistent("media", "Q:"));
        await world.FinishStartAsync(hold);
        await world.SettleAsync();

        world.AssertMatchesLatestInputs();
        Assert.Single(world.Tape.Of(Happened.MountSent, "nas"));
    }
}
