using Bosun.Configuration;
using Bosun.Probe;
using Bosun.Supervisor;
using static Bosun.Tests.Supervisor.Independent.EditsDuringDrain.EditsDuringDrainSpec;

namespace Bosun.Tests.Supervisor.Independent.EditsDuringDrain;

/// <summary>
/// bs-3fs: a host that is <see cref="MountState.Draining"/> is edited to <c>mode = "none"</c> and then, before
/// the drain confirms, edited back to on-demand or persistent. Written from the spec, not the implementation.
/// </summary>
/// <remarks>
/// <para>The spec these rest on:</para>
/// <list type="bullet">
/// <item><see cref="IMountSupervisor.ConfigChangedAsync"/>: "anything to <c>none</c> drains and stops supervising";
/// "<c>none</c> to anything begins supervising from <c>Disabled</c>, exactly as at startup, and so clears a user
/// park (bs-uzy.1)".</item>
/// <item>ADR-015, bs-uzy.1 correction item 2: "a parked host edited to <c>none</c> and later to <c>persistent</c>
/// (or <c>on-demand</c>) is no longer parked".</item>
/// <item>docs/ARCHITECTURE.md §4 rule 1 (Mounting only from Ready), rule 2 (deep probe first, failure to
/// Draining), rule 4 (never believe a drive is gone when it is not).</item>
/// </list>
/// </remarks>
public sealed class NoneAndBackDuringDrainSpecTests
{
    /// <summary>
    /// <b>Protects:</b> bs-3fs itself, for every drain cause and both tiers: the last edit (back out of
    /// <c>none</c>) decides the host's fate when the drain confirms. It ends administratively enabled and not
    /// <c>Disabled</c>, unparked; an on-demand host rests <c>Ready</c> without mounting (and a click still mounts
    /// it, so it really is supervised); a persistent host remounts, through a passing deep probe (I1).
    /// <b>Catches:</b> the second edit compared against the stale pre-<c>none</c> definition ("on-demand to
    /// on-demand, no change"), so nothing re-enables the host and it sits <c>Disabled</c> for good; the user park
    /// surviving the change out of <c>none</c>; a remount without a probe.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryDrainAndTier), MemberType = typeof(EditsDuringDrainSpec))]
    public async Task Edited_to_none_and_back_before_the_drain_confirms_the_host_ends_supervised(DrainKind kind, MountMode tier)
    {
        var d = await StartDrainingAsync(kind, tier);
        var h = d.H;

        await h.ReloadAsync(Config(None(d.Current)));
        Assert.Equal(MountState.Draining, h.State(Key));
        await h.ReloadAsync(Config(d.Current));
        Assert.Equal(MountState.Draining, h.State(Key));
        AssertDrainTouchedOnlyTheMountedDrive(h, d.DrainStart);

        await ConfirmDrainAsync(h);

        if (tier == MountMode.OnDemand)
        {
            await StepSecondsAsync(h, 120);
            var s = h.Snapshot(Key);
            AssertSupervised(s, OldDrive, "after none and back to on-demand");
            Assert.Equal(MountState.Ready, s.State);
            Assert.False(s.UserParked, "a change out of none clears a user park (bs-uzy.1)");
            Assert.Equal(0, AnyMountCallsAfter(h, d.DrainStart));
            Assert.Null(h.Rclone.FsAt(OldDrive));

            var beforeClick = Here(h);
            await h.MountAsync(Key);
            Assert.Equal(MountState.Mounted, h.State(Key));
            UnparkAndRepairEnd.UnparkSpec.AssertEveryMountPrecededByPassingDeepProbe(h.Log, Key, OldDrive, beforeClick);
        }
        else
        {
            await StepUntilAsync(h, () => h.State(Key) == MountState.Mounted, 400, "the persistent host's remount");
            var s = h.Snapshot(Key);
            AssertSupervised(s, OldDrive, "after none and back to persistent");
            Assert.False(s.UserParked, "a change out of none clears a user park (bs-uzy.1)");
            Assert.NotNull(h.Rclone.FsAt(OldDrive));
            Assert.Equal(1, AnyMountCallsAfter(h, d.DrainStart));
            UnparkAndRepairEnd.UnparkSpec.AssertEveryMountPrecededByPassingDeepProbe(h.Log, Key, OldDrive, d.DrainStart);
            AssertMountingOnlyFromReady(h);
        }
    }

    /// <summary>
    /// <b>Protects:</b> the other half of the same rule: a host edited to <c>none</c> during a drain and left
    /// there ends <c>Disabled</c>, administratively disabled, unmounted, and no longer probed ("stops
    /// supervising").
    /// <b>Catches:</b> a fix for bs-3fs that over-corrects and re-enables every host whose drain confirms
    /// (the queued <c>none</c> ignored); a <c>none</c> host that keeps being probed or is remounted.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryDrainAndTier), MemberType = typeof(EditsDuringDrainSpec))]
    public async Task Edited_to_none_during_a_drain_and_left_there_the_host_ends_Disabled_and_unsupervised(DrainKind kind, MountMode tier)
    {
        var d = await StartDrainingAsync(kind, tier);
        var h = d.H;

        await h.ReloadAsync(Config(None(d.Current)));
        AssertDrainTouchedOnlyTheMountedDrive(h, d.DrainStart);
        var shallowBefore = h.Probe.ShallowCount(Hostname);
        var deepBefore = h.Probe.DeepCount(Key);

        await ConfirmDrainAsync(h);
        await StepSecondsAsync(h, 300);

        var s = h.Snapshot(Key);
        Assert.Equal(MountState.Disabled, s.State);
        Assert.False(s.AdministrativelyEnabled, "a mode = none host is administratively disabled");
        Assert.Equal(0, AnyMountCallsAfter(h, d.DrainStart));
        Assert.Null(h.Rclone.FsAt(OldDrive));
        Assert.Equal(shallowBefore, h.Probe.ShallowCount(Hostname));
        Assert.Equal(deepBefore, h.Probe.DeepCount(Key));
    }

    /// <summary>
    /// <b>Protects:</b> the same sequence with the second edit landing just AFTER the drain confirmed (the host
    /// is already <c>Disabled</c> by the queued <c>none</c>). The edit out of <c>none</c> begins supervision
    /// exactly as at startup: enabled, unparked, on-demand <c>Ready</c>, persistent mounted after a probe. The
    /// boundary case of bs-3fs, where the queued definition has already become the live one.
    /// <b>Catches:</b> a fix that only handles "both edits inside the drain" and loses the user's park clearing
    /// (or the re-enable) when the drain wins the race.
    /// </summary>
    [Theory]
    [InlineData(MountMode.OnDemand)]
    [InlineData(MountMode.Persistent)]
    public async Task Edited_to_none_during_a_user_unmount_drain_and_back_after_it_confirms_the_host_is_supervised_and_unparked(MountMode tier)
    {
        var d = await StartDrainingAsync(DrainKind.UserUnmount, tier);
        var h = d.H;

        await h.ReloadAsync(Config(None(d.Current)));
        await ConfirmDrainAsync(h);
        await StepSecondsAsync(h, 30);
        Assert.Equal(MountState.Disabled, h.State(Key));
        Assert.False(h.Snapshot(Key).AdministrativelyEnabled);

        await h.ReloadAsync(Config(d.Current));

        if (tier == MountMode.OnDemand)
        {
            await StepSecondsAsync(h, 120);
            Assert.Equal(MountState.Ready, h.State(Key));
        }
        else
        {
            await StepUntilAsync(h, () => h.State(Key) == MountState.Mounted, 400, "the persistent host's mount");
            UnparkAndRepairEnd.UnparkSpec.AssertEveryMountPrecededByPassingDeepProbe(h.Log, Key, OldDrive, d.DrainStart);
        }

        var s = h.Snapshot(Key);
        AssertSupervised(s, OldDrive, "after the edit out of none");
        Assert.False(s.UserParked, "a change out of none clears a user park (bs-uzy.1)");
    }

    /// <summary>
    /// <b>Protects:</b> I1 on the remount bs-3fs's fix enables. After none-and-back-to-persistent, the host is
    /// unreachable when the drain confirms: it must go <c>Unreachable</c> and mount nothing until a probe passes.
    /// <b>Catches:</b> the fix "restoring" the host straight to <c>Ready</c> (or <c>Mounting</c>) from the drain
    /// completion instead of re-entering through <c>Disabled -&gt; Probing</c> (§4 rule 10).
    /// </summary>
    [Fact]
    public async Task After_none_and_back_to_persistent_an_unreachable_host_is_not_mounted_until_a_probe_passes()
    {
        var d = await StartDrainingAsync(DrainKind.ProbeFailures, MountMode.Persistent);
        var h = d.H;
        await h.ReloadAsync(Config(None(d.Current)));
        await h.ReloadAsync(Config(d.Current));
        h.Probe.SetShallow(Hostname, ShallowProbeOutcome.Timeout);

        await ConfirmDrainAsync(h);
        await StepSecondsAsync(h, 120);

        Assert.Equal(MountState.Unreachable, h.State(Key));
        Assert.True(h.Snapshot(Key).AdministrativelyEnabled);
        Assert.Equal(0, AnyMountCallsAfter(h, d.DrainStart));
        Assert.Null(h.Rclone.FsAt(OldDrive));

        h.Probe.SetShallow(Hostname, ShallowProbeOutcome.Success);
        await StepUntilAsync(h, () => h.State(Key) == MountState.Mounted, 600, "the remount once the host answers");
        UnparkAndRepairEnd.UnparkSpec.AssertEveryMountPrecededByPassingDeepProbe(h.Log, Key, OldDrive, d.DrainStart);
        AssertMountingOnlyFromReady(h);
    }

    /// <summary>
    /// <b>Protects:</b> §4 rule 2 on the same remount: a failing deep probe entering <c>Mounting</c> routes to
    /// <c>Draining</c> (a mount failure), never to <c>Mounted</c>, and the host keeps retrying as a supervised
    /// persistent host until a deep probe passes.
    /// <b>Catches:</b> the remount after the drain going around the deep probe, or a mount-failure drain whose
    /// completion re-applies the stale <c>none</c> and leaves the host <c>Disabled</c>.
    /// </summary>
    [Fact]
    public async Task After_none_and_back_to_persistent_a_failing_deep_probe_drains_and_the_host_keeps_retrying()
    {
        var d = await StartDrainingAsync(DrainKind.ConfigChange, MountMode.Persistent);
        var h = d.H;
        await h.ReloadAsync(Config(None(d.Current)));
        await h.ReloadAsync(Config(d.Current));
        h.Probe.SetDeep(Key, DeepProbeOutcome.Failed, times: 1);
        var before = h.Transitions(Key).Count;

        await ConfirmDrainAsync(h);
        await StepUntilAsync(h, () => h.State(Key) == MountState.Mounted, 600, "the remount after one failed deep probe");

        var later = h.Transitions(Key).Skip(before).ToList();
        Assert.Contains(later, t => t.From == MountState.Mounting && t.To == MountState.Draining && t.DrainCause == DrainCause.MountFailure);
        Assert.True(h.Snapshot(Key).AdministrativelyEnabled);
        Assert.False(h.Snapshot(Key).UserParked);
        UnparkAndRepairEnd.UnparkSpec.AssertEveryMountPrecededByPassingDeepProbe(h.Log, Key, OldDrive, d.DrainStart);
        AssertMountingOnlyFromReady(h);
    }
}
