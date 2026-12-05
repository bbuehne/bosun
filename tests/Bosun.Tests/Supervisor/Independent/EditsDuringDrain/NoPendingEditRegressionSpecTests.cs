using Bosun.Configuration;
using Bosun.Probe;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Independent.RemountAfterResume;
using static Bosun.Tests.Supervisor.Independent.EditsDuringDrain.EditsDuringDrainSpec;

namespace Bosun.Tests.Supervisor.Independent.EditsDuringDrain;

/// <summary>
/// Regression guards for the bs-3fs / bs-6i8o fix: edits that find NO earlier edit queued behind a drain must
/// behave exactly as <see cref="IMountSupervisor.ConfigChangedAsync"/> already specifies -- for hosts that are
/// <c>Ready</c>, <c>Unreachable</c> or <c>Disabled</c>, and for single edits during a user's unmount, which still
/// park (ADR-015 and its bs-uzy.1 correction: "a <c>persistent</c> to <c>on-demand</c> edit during a user unmount
/// still park[s] as before"). Written from the spec, not the implementation.
/// </summary>
public sealed class NoPendingEditRegressionSpecTests
{
    /// <summary>
    /// <b>Protects:</b> "anything to <c>none</c> ... stops supervising" and "<c>none</c> to anything begins
    /// supervising from <c>Disabled</c>" for an idle <c>Ready</c> on-demand host, with nothing draining.
    /// <b>Catches:</b> the fix routing every to-<c>none</c> edit through a "queue until the drain confirms" path
    /// that never completes when there is no drain, leaving the host enabled (or, on the way back, disabled).
    /// </summary>
    [Fact]
    public async Task A_Ready_on_demand_host_edited_to_none_and_back_is_disabled_then_supervised_again()
    {
        var host = Host(MountMode.OnDemand);
        var h = new RemountHarness(Config(host));
        await h.StartAsync();
        Assert.Equal(MountState.Ready, h.State(Key));

        await h.ReloadAsync(Config(None(host)));
        await StepSecondsAsync(h, 30);
        Assert.Equal(MountState.Disabled, h.State(Key));
        Assert.False(h.Snapshot(Key).AdministrativelyEnabled);

        await h.ReloadAsync(Config(host));
        await StepSecondsAsync(h, 30);
        AssertSupervised(h.Snapshot(Key), OldDrive, "after none and back with no drain");
        Assert.Equal(MountState.Ready, h.State(Key));
        Assert.Equal(0, h.Rclone.TotalMountCalls);
    }

    /// <summary>
    /// <b>Protects:</b> a drive edit on an idle <c>Ready</c> on-demand host takes effect at once (there is no
    /// drain to wait for): the snapshot shows the new letter and a click mounts there.
    /// <b>Catches:</b> the fix queueing every mount-affecting edit, so with no drain to apply it the edit is
    /// never applied and the click mounts at the old letter.
    /// </summary>
    [Fact]
    public async Task A_drive_edit_on_a_Ready_on_demand_host_applies_at_once()
    {
        var host = Host(MountMode.OnDemand);
        var h = new RemountHarness(Config(host));
        await h.StartAsync();

        await h.ReloadAsync(Config(WithDrive(host, NewDrive)));
        Assert.Equal(NewDrive, h.Snapshot(Key).Drive);
        Assert.Equal(MountState.Ready, h.State(Key));

        var from = Here(h);
        await h.MountAsync(Key);
        Assert.NotNull(h.Rclone.FsAt(NewDrive));
        Assert.Equal(0, h.Rclone.MountCount(OldDrive));
        AssertEveryMountPrecededByPassingDeepProbe(h.Log, Key, NewDrive, from);
    }

    /// <summary>
    /// <b>Protects:</b> a drive edit on an <c>Unreachable</c> persistent host: it is applied at once and the host
    /// mounts at the new letter once a probe passes (and never from <c>Unreachable</c>, I1).
    /// <b>Catches:</b> the edit held as "pending" with no drain to release it, so the host remounts at the old
    /// letter; a mount from <c>Unreachable</c>.
    /// </summary>
    [Fact]
    public async Task A_drive_edit_on_an_Unreachable_persistent_host_mounts_at_the_new_drive_once_reachable()
    {
        var host = Host(MountMode.Persistent);
        var h = new RemountHarness(Config(host));
        h.Probe.SetShallow(Hostname, ShallowProbeOutcome.Timeout);
        await h.StartAsync();
        await StepUntilAsync(h, () => h.State(Key) == MountState.Unreachable, 30, "setup: the host going Unreachable");

        await h.ReloadAsync(Config(WithDrive(host, NewDrive)));
        Assert.Equal(NewDrive, h.Snapshot(Key).Drive);
        h.Probe.SetShallow(Hostname, ShallowProbeOutcome.Success);
        await StepUntilAsync(h, () => h.State(Key) == MountState.Mounted, 600, "the mount once reachable");

        Assert.NotNull(h.Rclone.FsAt(NewDrive));
        Assert.Equal(0, h.Rclone.MountCount(OldDrive));
        AssertEveryMountPrecededByPassingDeepProbe(h.Log, Key, NewDrive, -1);
        AssertMountingOnlyFromReady(h);
    }

    /// <summary>
    /// <b>Protects:</b> a host configured <c>none</c> from startup (<c>Disabled</c>, nothing draining) edited to
    /// on-demand or persistent begins supervision: on-demand rests <c>Ready</c> unmounted, persistent mounts
    /// after a passing deep probe.
    /// <b>Catches:</b> the fix making the out-of-<c>none</c> path depend on a queued definition that only a
    /// drain sets, so a host that was simply <c>Disabled</c> is never re-enabled.
    /// </summary>
    [Theory]
    [InlineData(MountMode.OnDemand)]
    [InlineData(MountMode.Persistent)]
    public async Task A_Disabled_none_host_edited_to_a_tier_begins_supervision(MountMode tier)
    {
        var host = Host(tier);
        var h = new RemountHarness(Config(None(host)));
        await h.StartAsync();
        Assert.Equal(MountState.Disabled, h.State(Key));
        Assert.False(h.Snapshot(Key).AdministrativelyEnabled);

        await h.ReloadAsync(Config(host));

        if (tier == MountMode.OnDemand)
        {
            await StepSecondsAsync(h, 60);
            Assert.Equal(MountState.Ready, h.State(Key));
            Assert.Equal(0, h.Rclone.TotalMountCalls);
        }
        else
        {
            await StepUntilAsync(h, () => h.State(Key) == MountState.Mounted, 60, "the persistent host's mount");
            AssertEveryMountPrecededByPassingDeepProbe(h.Log, Key, OldDrive, -1);
        }

        AssertSupervised(h.Snapshot(Key), OldDrive, "after the edit out of none");
    }

    /// <summary>
    /// <b>Protects:</b> bs-uzy.1, verbatim: "a <c>persistent</c> to <c>on-demand</c> edit during a user unmount
    /// still park[s] as before". One edit, no earlier edit queued.
    /// <b>Catches:</b> the fix treating any tier edit during a user-unmount drain as un-parking.
    /// </summary>
    [Fact]
    public async Task Persistent_to_on_demand_during_a_user_unmount_drain_still_parks()
    {
        var d = await StartDrainingAsync(DrainKind.UserUnmount, MountMode.Persistent);
        var h = d.H;

        await h.ReloadAsync(Config(WithMode(d.Current, MountMode.OnDemand)));
        await ConfirmDrainAsync(h);
        await StepSecondsAsync(h, 120);

        var s = h.Snapshot(Key);
        Assert.Equal(MountState.Ready, s.State);
        Assert.True(s.UserParked);
        Assert.True(s.AdministrativelyEnabled);
        Assert.Equal(0, AnyMountCallsAfter(h, d.DrainStart));
    }

    /// <summary>
    /// <b>Protects:</b> a cosmetic-only edit (tab colour) during a user-unmount drain changes nothing about the
    /// drain: it completes as the user's unmount, the host is parked, and a persistent host is not remounted
    /// through its idle probes.
    /// <b>Catches:</b> bs-6i8o's fix ("the not-mount-affecting path drops any queued definition") also dropping
    /// the drain's park-on-completion, or re-enabling the host as if the edit had been a mode change.
    /// </summary>
    [Theory]
    [InlineData(MountMode.OnDemand)]
    [InlineData(MountMode.Persistent)]
    public async Task A_cosmetic_edit_during_a_user_unmount_drain_still_parks(MountMode tier)
    {
        var d = await StartDrainingAsync(DrainKind.UserUnmount, tier);
        var h = d.H;

        await h.ReloadAsync(Config(WithTab(d.Current, "#123456")));
        await ConfirmDrainAsync(h);
        await StepSecondsAsync(h, 300);

        var s = h.Snapshot(Key);
        Assert.Equal(MountState.Ready, s.State);
        Assert.True(s.UserParked);
        Assert.True(s.AdministrativelyEnabled);
        Assert.Equal(OldDrive, s.Drive);
        Assert.Equal(0, AnyMountCallsAfter(h, d.DrainStart));
    }
}
