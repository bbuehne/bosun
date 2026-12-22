namespace Bosun.Tests.Hosting.Independent.StartupWindow;

/// <summary>
/// bs-dh6n: an edit of hosts.toml and a restart of rclone, each provisioning the remotes, overlap while the
/// supervisor's start is running. Whichever finishes last, the remotes and what the user is told must match
/// the latest config and the rcd that is running now.
/// </summary>
public sealed class ConfigChangeOverlappingProvisioningSpecTests
{
    [Fact]
    public async Task An_edit_made_while_a_recovery_is_provisioning_is_not_overwritten_by_the_older_address()
    {
        // The recovery works from the config it read when it began. If its write for nas lands after the
        // edit's, the drive comes back showing the old machine's files, and nothing on screen says so.
        await using var world = new StartupWorld(Edits.Before);
        var hold = await world.StartHeldAtAsync("shallow:media");
        var recovery = world.Checkpoints.Arm("provision:nas");
        await world.RestartRcloneAsync();
        await recovery.Entered.WaitAsync(StartupWorld.Guard);

        // The edit's own round is written first: the start's, the held one's and the edit's make three.
        world.Publish(Edits.After("move mounted to another machine"));
        Assert.Equal(3, world.Provisions("nas"));
        Assert.Equal("nas.b.example.com", world.Rclone.RemoteHostname("nas"));
        recovery.Release();
        await world.FinishStartAsync(hold);

        await world.SettleAsync();
        world.AssertMatchesLatestInputs();
    }

    [Fact]
    public async Task A_remote_the_new_rcd_did_accept_is_not_reported_as_failed_by_an_edit_that_met_the_old_one()
    {
        // The edit's call for nas is under way when rclone is restarted, so it fails; the restart then
        // provisions every remote. The failure is about a process that no longer exists.
        await using var world = new StartupWorld(Edits.Before);
        var hold = await world.StartHeldAtAsync("shallow:media");
        var call = world.Checkpoints.Arm("provision:nas");
        world.Publish(Edits.After("add persistent"));
        await call.Entered.WaitAsync(StartupWorld.Guard);

        await world.RestartRcloneAsync();
        await world.Orchestrator.WhenRcloneReconciledAsync().WaitAsync(StartupWorld.Guard);
        call.Release();
        await world.FinishStartAsync(hold);

        await world.SettleAsync();
        world.AssertMatchesLatestInputs();
    }
}
