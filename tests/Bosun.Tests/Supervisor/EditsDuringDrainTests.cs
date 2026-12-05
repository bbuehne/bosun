using Bosun.Configuration;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Independent.RemountAfterResume;
using static Bosun.Tests.Supervisor.Independent.UnparkAndRepairEnd.UnparkSpec;

namespace Bosun.Tests.Supervisor;

/// <summary>
/// bs-3fs: a second config edit that lands while a drain is still running is judged against the
/// newest definition the supervisor has been given (the queued one), not the one the drain is still
/// unmounting. Edited to <c>none</c> and back again before the drain confirms, the host must not end
/// up disabled.
/// </summary>
/// <remarks>Fakes and a fake clock only (see <see cref="RemountHarness"/>).</remarks>
public sealed class EditsDuringDrainTests
{
    private static HostConfig NoneHost() => WithMode(OnDemandHost(), MountMode.None);

    /// <summary>An on-demand host the user mounted and then unmounted, the unmount held in Draining
    /// until the third unmount call confirms it.</summary>
    private static async Task<RemountHarness> DrainingUserUnmountOfOnDemandAsync()
    {
        var h = new RemountHarness(Config(OnDemandHost()));
        await h.StartAsync();
        await h.MountAsync(Key);
        h.Rclone.ConfirmUnmountAtCall(Drive, 2);
        await h.UnmountAsync(Key);
        Assert.Equal(MountState.Draining, h.State(Key));
        return h;
    }

    [Fact]
    public async Task Edited_to_none_and_back_to_on_demand_during_a_user_unmount_drain_ends_enabled_and_unparked()
    {
        var h = await DrainingUserUnmountOfOnDemandAsync();
        var from = Here(h.Log);

        await h.ReloadAsync(Config(NoneHost()));
        await h.ReloadAsync(Config(OnDemandHost()));
        Assert.Equal(MountState.Draining, h.State(Key));
        await h.AdvanceSecondsAsync(120);

        var s = h.Snapshot(Key);
        Assert.True(s.AdministrativelyEnabled, "the host's latest mode is on-demand, so it must be supervised");
        Assert.Equal(MountState.Ready, s.State);
        Assert.False(s.UserParked, "a mode change out of none clears the park (bs-uzy.1)");
        Assert.Equal(0, MountCallsAfter(h.Log, Drive, from));
    }

    [Fact]
    public async Task Edited_to_none_and_back_to_persistent_during_a_user_unmount_drain_remounts_after_a_probe()
    {
        var h = await DrainingUserUnmountOfOnDemandAsync();
        var from = Here(h.Log);

        await h.ReloadAsync(Config(NoneHost()));
        await h.ReloadAsync(Config(WithMode(OnDemandHost(), MountMode.Persistent)));
        Assert.Equal(MountState.Draining, h.State(Key));
        Assert.Equal(0, MountCallsAfter(h.Log, Drive, from));
        await h.AdvanceSecondsAsync(120);

        var s = h.Snapshot(Key);
        Assert.True(s.AdministrativelyEnabled);
        Assert.False(s.UserParked);
        Assert.Equal(MountState.Mounted, s.State);
        Assert.Equal(1, MountCallsAfter(h.Log, Drive, from));
        AssertEveryMountPrecededByPassingDeepProbe(h.Log, Key, Drive, from);
    }

    [Fact]
    public async Task Edited_to_none_and_back_while_the_none_edit_is_still_draining_the_mount_ends_enabled()
    {
        var h = new RemountHarness(Config(OnDemandHost()));
        await h.StartAsync();
        await h.MountAsync(Key);
        Assert.Equal(MountState.Mounted, h.State(Key));
        h.Rclone.ConfirmUnmountAtCall(Drive, 2);

        await h.ReloadAsync(Config(NoneHost()));
        Assert.Equal(MountState.Draining, h.State(Key));
        await h.ReloadAsync(Config(OnDemandHost()));
        await h.AdvanceSecondsAsync(120);

        var s = h.Snapshot(Key);
        Assert.True(s.AdministrativelyEnabled);
        Assert.Equal(MountState.Ready, s.State);
        Assert.False(s.UserParked);
        Assert.Null(h.Rclone.FsAt(Drive));
    }

    [Fact]
    public async Task Edited_to_none_during_a_drain_and_left_there_ends_disabled()
    {
        var h = await DrainingUserUnmountOfOnDemandAsync();

        await h.ReloadAsync(Config(NoneHost()));
        await h.AdvanceSecondsAsync(120);

        var s = h.Snapshot(Key);
        Assert.False(s.AdministrativelyEnabled);
        Assert.Equal(MountState.Disabled, s.State);
    }

    [Fact]
    public async Task Edited_to_none_and_back_during_a_drain_keeps_unmounting_the_live_drive()
    {
        var h = await DrainingUserUnmountOfOnDemandAsync();

        await h.ReloadAsync(Config(NoneHost()));
        await h.ReloadAsync(Config(OnDemandHost() with { Mount = OnDemandHost().Mount with { Drive = "R:" } }));
        Assert.Equal(Drive, h.Snapshot(Key).Drive);
        await h.AdvanceSecondsAsync(120);

        Assert.Null(h.Rclone.FsAt(Drive));
        var s = h.Snapshot(Key);
        Assert.Equal("R:", s.Drive);
        Assert.Equal(MountState.Ready, s.State);
    }

    [Fact]
    public async Task A_later_edit_that_reverts_a_queued_drive_change_is_what_applies_when_the_drain_confirms()
    {
        var h = await DrainingUserUnmountOfOnDemandAsync();

        // The first edit moves the drive: queued until the drain confirms.
        await h.ReloadAsync(Config(OnDemandHost() with { Mount = OnDemandHost().Mount with { Drive = "R:" } }));
        // The second puts the drive back and changes only the tab colour.
        var host = OnDemandHost();
        await h.ReloadAsync(Config(host with { Session = host.Session with { TabColor = "#112233" } }));
        await h.AdvanceSecondsAsync(120);

        Assert.Equal(Drive, h.Snapshot(Key).Drive);
    }
}
