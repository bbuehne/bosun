using Bosun.Configuration;
using Bosun.Supervisor;
using static Bosun.Tests.Supervisor.Independent.EditsDuringDrain.EditsDuringDrainSpec;

namespace Bosun.Tests.Supervisor.Independent.EditsDuringDrain;

/// <summary>
/// Several edits inside one drain (bs-6i8o and the sequences around bs-3fs). The rule under test: the
/// definition in effect once the drain confirms is the LAST edit's, whatever the sequence; and until the drain
/// confirms, the only drive touched is the one actually mounted. Written from the spec, not the implementation.
/// </summary>
/// <remarks>
/// <para>The spec these rest on:</para>
/// <list type="bullet">
/// <item><see cref="IMountSupervisor.ConfigChangedAsync"/>: "a per-host diff against the field the host's config
/// actually used to be decides what happens"; mount-affecting edits drain "and the normal path remounts it --
/// never directly, always re-probed first (Invariant I1)".</item>
/// <item>docs/ARCHITECTURE.md §4 rule 4: "Never leave the state machine believing a drive is gone when it is
/// not." A drain checks <c>mount/listmounts</c> by letter, so it must keep checking the letter that is mounted.</item>
/// <item>ADR-015, bs-uzy.1 correction: an edit to <c>persistent</c> while the user's unmount is still draining
/// means the drain's completion does not park; a change out of <c>none</c> clears a park; "any other edit" does
/// not.</item>
/// </list>
/// </remarks>
public sealed class MultipleEditsDuringDrainSpecTests
{
    // ---------------------------------------------------------------- bs-6i8o

    /// <summary>
    /// <b>Protects:</b> bs-6i8o: edit 1 changes the drive (a mount-affecting change, queued until the drain
    /// confirms); edit 2 puts the drive back and changes only the tab colour. The host must end on edit 2's
    /// drive, for every drain cause and tier; and a mount (automatic for an unparked persistent host, a click
    /// otherwise) lands at that drive and never at edit 1's.
    /// <b>Catches:</b> edit 2 judged "cosmetic" against the live definition and applied at once while edit 1's
    /// queued definition stays queued and is applied over it at the drain's completion, so the drive moves to a
    /// letter the user already took back.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryDrainAndTier), MemberType = typeof(EditsDuringDrainSpec))]
    public async Task A_drive_change_reverted_by_a_later_cosmetic_edit_ends_on_the_reverted_drive(DrainKind kind, MountMode tier)
    {
        var d = await StartDrainingAsync(kind, tier);
        var h = d.H;

        await h.ReloadAsync(Config(WithDrive(d.Current, NewDrive)));
        await h.ReloadAsync(Config(WithTab(d.Current, "#abcdef")));
        AssertDrainTouchedOnlyTheMountedDrive(h, d.DrainStart);

        await ConfirmDrainAsync(h);
        var parkedPersistent = tier == MountMode.Persistent && kind == DrainKind.UserUnmount;
        if (tier == MountMode.Persistent && !parkedPersistent)
        {
            await StepUntilAsync(h, () => h.State(Key) == MountState.Mounted, 400, "the persistent host's remount");
        }
        else
        {
            await StepSecondsAsync(h, 120);
            Assert.Equal(MountState.Ready, h.State(Key));
            Assert.Equal(OldDrive, h.Snapshot(Key).Drive);
            Assert.Equal(kind == DrainKind.UserUnmount, h.Snapshot(Key).UserParked);
            await h.MountAsync(Key);
        }

        var s = h.Snapshot(Key);
        Assert.Equal(MountState.Mounted, s.State);
        Assert.Equal(OldDrive, s.Drive);
        Assert.NotNull(h.Rclone.FsAt(OldDrive));
        Assert.Null(h.Rclone.FsAt(NewDrive));
        Assert.Equal(0, h.Rclone.MountCount(NewDrive));
        Assert.Equal(0, h.Rclone.UnmountCount(NewDrive));
        AssertEveryMountPrecededByPassingDeepProbe(h.Log, Key, OldDrive, d.DrainStart);
    }

    // ---------------------------------------------------------------- sequences through none

    /// <summary>
    /// <b>Protects:</b> none, then on-demand with a NEW drive: the host ends on-demand, supervised, at the new
    /// drive, resting <c>Ready</c>; a click mounts there (after a deep probe) and nothing ever mounts at the old.
    /// <b>Catches:</b> the drive in the last edit lost because the edit out of <c>none</c> restored the pre-none
    /// definition; or bs-3fs (host left <c>Disabled</c>).
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryDrainAndTier), MemberType = typeof(EditsDuringDrainSpec))]
    public async Task None_then_on_demand_with_a_new_drive_ends_on_demand_at_the_new_drive(DrainKind kind, MountMode tier)
    {
        var d = await StartDrainingAsync(kind, tier);
        var h = d.H;
        var last = WithDrive(WithMode(d.Current, MountMode.OnDemand), NewDrive);

        await h.ReloadAsync(Config(None(d.Current)));
        await h.ReloadAsync(Config(last));
        AssertDrainTouchedOnlyTheMountedDrive(h, d.DrainStart);

        await ConfirmDrainAsync(h);
        await StepSecondsAsync(h, 120);

        var s = h.Snapshot(Key);
        AssertSupervised(s, NewDrive, "after none then on-demand at a new drive");
        Assert.Equal(MountState.Ready, s.State);
        Assert.False(s.UserParked, "a change out of none clears a user park (bs-uzy.1)");
        Assert.Equal(0, AnyMountCallsAfter(h, d.DrainStart));

        var beforeClick = Here(h);
        await h.MountAsync(Key);
        Assert.Equal(MountState.Mounted, h.State(Key));
        Assert.NotNull(h.Rclone.FsAt(NewDrive));
        Assert.Null(h.Rclone.FsAt(OldDrive));
        Assert.Equal(1, h.Rclone.MountCount(OldDrive));
        AssertEveryMountPrecededByPassingDeepProbe(h.Log, Key, NewDrive, beforeClick);
    }

    /// <summary>
    /// <b>Protects:</b> none, then persistent, then on-demand, all inside a drain of a persistent host: the last
    /// edit (on-demand) wins, so the host rests <c>Ready</c>, enabled, unparked, and is NOT auto-mounted.
    /// <b>Catches:</b> the middle edit's "persistent, mount when Ready" (or "do not park on completion") left
    /// standing after the third edit replaced it, auto-mounting an on-demand host; or bs-3fs.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryPersistentDrain), MemberType = typeof(EditsDuringDrainSpec))]
    public async Task None_then_persistent_then_on_demand_ends_on_demand_and_unmounted(DrainKind kind)
    {
        var d = await StartDrainingAsync(kind, MountMode.Persistent);
        var h = d.H;

        await h.ReloadAsync(Config(None(d.Current)));
        await h.ReloadAsync(Config(d.Current));
        await h.ReloadAsync(Config(WithMode(d.Current, MountMode.OnDemand)));
        AssertDrainTouchedOnlyTheMountedDrive(h, d.DrainStart);

        await ConfirmDrainAsync(h);
        await StepSecondsAsync(h, 300);

        var s = h.Snapshot(Key);
        AssertSupervised(s, OldDrive, "after none, persistent, on-demand");
        Assert.Equal(MountState.Ready, s.State);
        Assert.False(s.UserParked, "a change out of none clears a user park (bs-uzy.1)");
        Assert.Equal(0, AnyMountCallsAfter(h, d.DrainStart));
        Assert.Null(h.Rclone.FsAt(OldDrive));
    }

    /// <summary>
    /// <b>Protects:</b> on-demand, then none, then none again (a second save that changes only the display
    /// name): the host ends <c>Disabled</c> and administratively disabled.
    /// <b>Catches:</b> the second <c>none</c> save compared against the live (on-demand) definition and taken as
    /// a mode change that re-enables, or as a cosmetic edit that drops the queued <c>none</c>.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryOnDemandDrain), MemberType = typeof(EditsDuringDrainSpec))]
    public async Task None_then_none_again_ends_Disabled(DrainKind kind)
    {
        var d = await StartDrainingAsync(kind, MountMode.OnDemand);
        var h = d.H;

        await h.ReloadAsync(Config(None(d.Current)));
        await h.ReloadAsync(Config(None(d.Current) with { DisplayName = "renamed" }));
        AssertDrainTouchedOnlyTheMountedDrive(h, d.DrainStart);

        await ConfirmDrainAsync(h);
        await StepSecondsAsync(h, 300);

        var s = h.Snapshot(Key);
        Assert.Equal(MountState.Disabled, s.State);
        Assert.False(s.AdministrativelyEnabled);
        Assert.Equal(0, AnyMountCallsAfter(h, d.DrainStart));
    }

    /// <summary>
    /// <b>Protects:</b> a drive change, then none, then persistent at a THIRD drive, inside a probe-failure drain:
    /// the host ends persistent and mounted at the third drive (through a deep probe), never at the second.
    /// <b>Catches:</b> any one of the three edits other than the last surviving into the definition applied at
    /// completion.
    /// </summary>
    [Fact]
    public async Task Drive_change_then_none_then_persistent_at_a_third_drive_mounts_at_the_third_drive()
    {
        var d = await StartDrainingAsync(DrainKind.ProbeFailures, MountMode.Persistent);
        var h = d.H;

        await h.ReloadAsync(Config(WithDrive(d.Current, NewDrive)));
        await h.ReloadAsync(Config(None(d.Current)));
        await h.ReloadAsync(Config(WithDrive(d.Current, ThirdDrive)));
        AssertDrainTouchedOnlyTheMountedDrive(h, d.DrainStart);

        await ConfirmDrainAsync(h);
        await StepUntilAsync(h, () => h.State(Key) == MountState.Mounted, 400, "the persistent host's mount");

        Assert.Equal(ThirdDrive, h.Snapshot(Key).Drive);
        Assert.NotNull(h.Rclone.FsAt(ThirdDrive));
        Assert.Equal(0, h.Rclone.MountCount(NewDrive));
        Assert.Equal(1, h.Rclone.MountCount(OldDrive));
        AssertEveryMountPrecededByPassingDeepProbe(h.Log, Key, ThirdDrive, d.DrainStart);
        AssertMountingOnlyFromReady(h);
    }

    // ---------------------------------------------------------------- the drain keeps unmounting the mounted letter

    /// <summary>
    /// <b>Protects:</b> §4 rule 4 under edits: while edits move the configured drive from Q: to R: to S: (through
    /// none), the unmount the drain keeps retrying is still Q:, and the drain stays open as long as Q: is still
    /// listed by <c>mount/listmounts</c>. Only once Q: is really gone does the host move on, to S:.
    /// <b>Catches:</b> the drain retrying (or verifying) at the newly configured letter, which "confirms" at once
    /// because nothing is mounted at R:/S:, leaving Q: mounted while the supervisor believes the host is down,
    /// the wedged-Explorer failure this project exists to prevent; or a mount before the drain confirms.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryOnDemandDrain), MemberType = typeof(EditsDuringDrainSpec))]
    public async Task Throughout_the_drain_only_the_mounted_letter_is_unmounted_and_the_drain_waits_for_it(DrainKind kind)
    {
        var d = await StartDrainingAsync(kind, MountMode.OnDemand);
        var h = d.H;
        var unmountsBefore = h.Rclone.UnmountCount(OldDrive);

        await h.ReloadAsync(Config(WithDrive(d.Current, NewDrive)));
        await StepSecondsAsync(h, 12);
        await h.ReloadAsync(Config(None(d.Current)));
        await StepSecondsAsync(h, 12);
        await h.ReloadAsync(Config(WithDrive(d.Current, ThirdDrive)));
        await StepSecondsAsync(h, 12);

        Assert.Equal(MountState.Draining, h.State(Key));
        Assert.True(
            h.Rclone.UnmountCount(OldDrive) > unmountsBefore,
            "the drain stopped retrying the unmount of the letter that is still mounted");
        AssertDrainTouchedOnlyTheMountedDrive(h, d.DrainStart);
        Assert.Equal(0, h.Rclone.UnmountCount(NewDrive));
        Assert.Equal(0, h.Rclone.UnmountCount(ThirdDrive));

        await ConfirmDrainAsync(h);
        await StepSecondsAsync(h, 60);

        var s = h.Snapshot(Key);
        AssertSupervised(s, ThirdDrive, "after the drain");
        Assert.Equal(MountState.Ready, s.State);
        Assert.Null(h.Rclone.FsAt(OldDrive));
        Assert.Equal(0, AnyMountCallsAfter(h, d.DrainStart));
    }

    // ---------------------------------------------------------------- parking across several edits

    /// <summary>
    /// <b>Protects:</b> bs-uzy.1 item 1 across two edits: during the user's unmount of a persistent host, an edit
    /// to on-demand (keeps the park) and then back to persistent ("use this drive again"). The last edit is an
    /// on-demand-to-persistent change, so the drain's completion must not park, and the host remounts through a
    /// probe.
    /// <b>Catches:</b> the second edit compared against the live definition (persistent to persistent: "no
    /// change"), so the drain completes as a plain user unmount and parks a host the user just asked to use.
    /// </summary>
    [Fact]
    public async Task Persistent_to_on_demand_and_back_during_a_user_unmount_drain_unparks_and_remounts()
    {
        var d = await StartDrainingAsync(DrainKind.UserUnmount, MountMode.Persistent);
        var h = d.H;

        await h.ReloadAsync(Config(WithMode(d.Current, MountMode.OnDemand)));
        await h.ReloadAsync(Config(d.Current));
        AssertDrainTouchedOnlyTheMountedDrive(h, d.DrainStart);

        await ConfirmDrainAsync(h);
        await StepUntilAsync(h, () => h.State(Key) == MountState.Mounted, 400, "the persistent host's remount");

        Assert.False(h.Snapshot(Key).UserParked);
        AssertEveryMountPrecededByPassingDeepProbe(h.Log, Key, OldDrive, d.DrainStart);
        AssertMountingOnlyFromReady(h);
    }

    /// <summary>
    /// <b>Protects:</b> during the user's unmount of an on-demand host, a drive change (queued) and then a change
    /// to persistent at that new drive: the host ends unparked, persistent, mounted at the new drive.
    /// <b>Catches:</b> the tier change ignored because the second edit is diffed against the live definition and
    /// classified only as "mount-affecting", leaving the host parked; or the old letter remounted.
    /// </summary>
    [Fact]
    public async Task Drive_change_then_persistent_during_a_user_unmount_drain_unparks_and_mounts_at_the_new_drive()
    {
        var d = await StartDrainingAsync(DrainKind.UserUnmount, MountMode.OnDemand);
        var h = d.H;
        var moved = WithDrive(d.Current, NewDrive);

        await h.ReloadAsync(Config(moved));
        await h.ReloadAsync(Config(WithMode(moved, MountMode.Persistent)));
        AssertDrainTouchedOnlyTheMountedDrive(h, d.DrainStart);

        await ConfirmDrainAsync(h);
        await StepUntilAsync(h, () => h.State(Key) == MountState.Mounted, 400, "the persistent host's mount");

        var s = h.Snapshot(Key);
        Assert.False(s.UserParked);
        Assert.Equal(NewDrive, s.Drive);
        Assert.NotNull(h.Rclone.FsAt(NewDrive));
        Assert.Equal(1, h.Rclone.MountCount(OldDrive));
        AssertEveryMountPrecededByPassingDeepProbe(h.Log, Key, NewDrive, d.DrainStart);
    }

    // ---------------------------------------------------------------- a single queued edit

    /// <summary>
    /// <b>Protects:</b> a single mount-affecting edit during a user-unmount drain: it is applied once the drain
    /// confirms (the host rests at the new drive), and it is not one of the acts that clears a park (ADR-015:
    /// "no other edit does either").
    /// <b>Catches:</b> the queued definition never applied (host still at the old drive); or the edit replacing
    /// the drain's cause so the user's unmount is forgotten and the host is not parked.
    /// </summary>
    [Theory]
    [InlineData(MountMode.OnDemand)]
    [InlineData(MountMode.Persistent)]
    public async Task A_drive_edit_during_a_user_unmount_drain_moves_the_drive_and_still_parks(MountMode tier)
    {
        var d = await StartDrainingAsync(DrainKind.UserUnmount, tier);
        var h = d.H;

        await h.ReloadAsync(Config(WithDrive(d.Current, NewDrive)));
        AssertDrainTouchedOnlyTheMountedDrive(h, d.DrainStart);
        await ConfirmDrainAsync(h);
        await StepSecondsAsync(h, 300);

        var s = h.Snapshot(Key);
        Assert.Equal(MountState.Ready, s.State);
        Assert.Equal(NewDrive, s.Drive);
        Assert.True(s.UserParked, "a drive edit does not clear the park the user's unmount set");
        Assert.Equal(0, AnyMountCallsAfter(h, d.DrainStart));

        var beforeClick = Here(h);
        await h.MountAsync(Key);
        Assert.NotNull(h.Rclone.FsAt(NewDrive));
        AssertEveryMountPrecededByPassingDeepProbe(h.Log, Key, NewDrive, beforeClick);
    }

    /// <summary>
    /// <b>Protects:</b> a single mount-affecting edit during a probe-failure drain of a persistent host: the
    /// host remounts at the new drive after the drain confirms (through a deep probe), never at the old.
    /// <b>Catches:</b> the queued definition dropped at completion (remounted at the old drive) or applied before
    /// the drain confirmed (a mount at the new drive while the old one is still up).
    /// </summary>
    [Fact]
    public async Task A_drive_edit_during_a_probe_failure_drain_is_applied_when_the_drain_confirms()
    {
        var d = await StartDrainingAsync(DrainKind.ProbeFailures, MountMode.Persistent);
        var h = d.H;

        await h.ReloadAsync(Config(WithDrive(d.Current, NewDrive)));
        await StepSecondsAsync(h, 12);
        AssertDrainTouchedOnlyTheMountedDrive(h, d.DrainStart);

        await ConfirmDrainAsync(h);
        await StepUntilAsync(h, () => h.State(Key) == MountState.Mounted, 400, "the persistent host's remount");

        Assert.Equal(NewDrive, h.Snapshot(Key).Drive);
        Assert.NotNull(h.Rclone.FsAt(NewDrive));
        Assert.Null(h.Rclone.FsAt(OldDrive));
        Assert.Equal(1, h.Rclone.MountCount(OldDrive));
        AssertEveryMountPrecededByPassingDeepProbe(h.Log, Key, NewDrive, d.DrainStart);
    }
}
