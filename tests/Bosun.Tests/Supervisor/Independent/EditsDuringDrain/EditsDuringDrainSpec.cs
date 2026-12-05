using Bosun.Configuration;
using Bosun.Probe;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Independent.RemountAfterResume;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor.Independent.EditsDuringDrain;

/// <summary>Why the host is draining when the edits land. Public only because xUnit theory
/// parameters on public methods must be.</summary>
public enum DrainKind
{
    /// <summary>The user's tray Unmount (<see cref="DrainCause.UserUnmount"/>).</summary>
    UserUnmount,

    /// <summary>A mount-affecting edit of the mounted host (<c>mount.remote_path</c>).</summary>
    ConfigChange,

    /// <summary><c>failures_before_unmount</c> consecutive shallow-probe failures while mounted.</summary>
    ProbeFailures,

    /// <summary>An on-demand host's <c>idle_unmount_seconds</c> elapsing. On-demand only.</summary>
    IdleTimeout,
}

/// <summary>
/// Shared fixtures and assertions for the bs-3fs / bs-6i8o tests in this folder: edits that land while a
/// host is <see cref="MountState.Draining"/>. Written from <see cref="IMountSupervisor.ConfigChangedAsync"/>'s
/// contract, docs/ARCHITECTURE.md §4 rules 1, 2, 4, 9 and 10, and ADR-015's bs-uzy / bs-uzy.1 amendments --
/// not from the implementation.
/// </summary>
/// <remarks>
/// <para>
/// How a drain is held open: the <see cref="Fakes.RcloneDouble"/> is told the mount at the old letter only
/// disappears on an unmount call that never comes (<c>int.MaxValue</c>), so <c>mount/listmounts</c> keeps
/// listing it and the drain cannot confirm. <see cref="ConfirmDrainAsync"/> then lets the NEXT unmount call
/// take effect. No test advances the clock while the edits are being made, so the edits all land inside one
/// drain.
/// </para>
/// <para>
/// Fakes and a fake clock only: no real rclone, drive letter, host, fragment path or wt.exe.
/// </para>
/// </remarks>
internal static class EditsDuringDrainSpec
{
    public const string Key = "od";
    public const string OldDrive = "Q:";
    public const string NewDrive = "R:";
    public const string ThirdDrive = "S:";
    public const string ChangedRemotePath = "/srv/changed";

    public static string Hostname => RemountHarness.HostnameOf(Key);

    /// <summary>Every (drain cause, starting tier) pair. An idle timeout exists only for on-demand hosts.</summary>
    public static TheoryData<DrainKind, MountMode> EveryDrainAndTier() => new()
    {
        { DrainKind.UserUnmount, MountMode.OnDemand },
        { DrainKind.UserUnmount, MountMode.Persistent },
        { DrainKind.ConfigChange, MountMode.OnDemand },
        { DrainKind.ConfigChange, MountMode.Persistent },
        { DrainKind.ProbeFailures, MountMode.OnDemand },
        { DrainKind.ProbeFailures, MountMode.Persistent },
        { DrainKind.IdleTimeout, MountMode.OnDemand },
    };

    /// <summary>Every drain cause an on-demand host can have.</summary>
    public static TheoryData<DrainKind> EveryOnDemandDrain() => new()
    {
        DrainKind.UserUnmount,
        DrainKind.ConfigChange,
        DrainKind.ProbeFailures,
        DrainKind.IdleTimeout,
    };

    /// <summary>Every drain cause a persistent host can have.</summary>
    public static TheoryData<DrainKind> EveryPersistentDrain() => new()
    {
        DrainKind.UserUnmount,
        DrainKind.ConfigChange,
        DrainKind.ProbeFailures,
    };

    public static HostConfig Host(MountMode tier, int idleUnmountSeconds = 0) => tier switch
    {
        MountMode.OnDemand => HostFixtures.OnDemand(Key, drive: OldDrive, idleUnmountSeconds: idleUnmountSeconds),
        MountMode.Persistent => HostFixtures.Persistent(Key, drive: OldDrive),
        _ => throw new ArgumentOutOfRangeException(nameof(tier)),
    };

    public static BosunConfig Config(params HostConfig[] hosts) => HostFixtures.Build(HostFixtures.Global(), hosts);

    /// <summary><paramref name="host"/> with <c>mount.mode = "none"</c> (and so no other mount fields).</summary>
    public static HostConfig None(HostConfig host) => host with { Mount = new MountConfig { Mode = MountMode.None } };

    /// <summary><paramref name="host"/> (never a <c>none</c> host) with only <c>mount.mode</c> changed.</summary>
    public static HostConfig WithMode(HostConfig host, MountMode mode) =>
        host with { Mount = host.Mount with { Mode = mode } };

    public static HostConfig WithDrive(HostConfig host, string drive) =>
        host with { Mount = host.Mount with { Drive = drive } };

    /// <summary>A cosmetic-only edit: the tab colour.</summary>
    public static HostConfig WithTab(HostConfig host, string colour) =>
        host with { Session = host.Session with { TabColor = colour } };

    /// <summary>
    /// Builds a host of <paramref name="tier"/>, mounts it at <see cref="OldDrive"/> (the user's click for
    /// on-demand, the tier's own auto-mount for persistent), makes its unmount unable to confirm, and puts it
    /// into <see cref="MountState.Draining"/> for <paramref name="kind"/>. Asserts the setup really is that.
    /// </summary>
    public static async Task<DrainingHost> StartDrainingAsync(DrainKind kind, MountMode tier)
    {
        if (kind == DrainKind.IdleTimeout && tier != MountMode.OnDemand)
        {
            throw new ArgumentException("an idle timeout drains on-demand hosts only", nameof(kind));
        }

        var host = Host(tier, kind == DrainKind.IdleTimeout ? 30 : 0);
        var h = new RemountHarness(Config(host));
        await h.StartAsync();
        if (tier == MountMode.OnDemand)
        {
            await h.MountAsync(Key);
        }
        else
        {
            await StepUntilAsync(h, () => h.State(Key) == MountState.Mounted, 30, "setup: the persistent host's auto-mount");
        }

        Assert.Equal(MountState.Mounted, h.State(Key));
        Assert.NotNull(h.Rclone.FsAt(OldDrive));

        h.Rclone.ConfirmUnmountAtCall(OldDrive, int.MaxValue);
        var drainStart = Here(h);
        var transitionsBefore = h.Transitions(Key).Count;
        var current = host;
        DrainCause expectedCause;
        switch (kind)
        {
            case DrainKind.UserUnmount:
                expectedCause = DrainCause.UserUnmount;
                await h.UnmountAsync(Key);
                break;
            case DrainKind.ConfigChange:
                expectedCause = DrainCause.ConfigChanged;
                current = host with { Mount = host.Mount with { RemotePath = ChangedRemotePath } };
                await h.ReloadAsync(Config(current));
                break;
            case DrainKind.ProbeFailures:
                expectedCause = DrainCause.Automatic;
                h.Probe.SetShallow(Hostname, ShallowProbeOutcome.Timeout);
                await StepUntilAsync(h, () => h.State(Key) == MountState.Draining, 600, "setup: the probe-failure drain");
                h.Probe.SetShallow(Hostname, ShallowProbeOutcome.Success);
                break;
            case DrainKind.IdleTimeout:
                expectedCause = DrainCause.IdleTimeout;
                await StepUntilAsync(h, () => h.State(Key) == MountState.Draining, 900, "setup: the idle-timeout drain");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }

        Assert.Equal(MountState.Draining, h.State(Key));
        Assert.NotNull(h.Rclone.FsAt(OldDrive));
        var causes = h.Transitions(Key).Skip(transitionsBefore)
            .Where(t => t.To == MountState.Draining).Select(t => t.DrainCause).ToList();
        Assert.Equal([expectedCause], causes);
        return new DrainingHost(h, current, drainStart);
    }

    /// <summary>Lets the next unmount at <paramref name="drive"/> take effect and steps until the drain
    /// leaves <see cref="MountState.Draining"/>. Asserts the drain left only after that unmount, and that
    /// nothing was mounted before it (a persistent host may legitimately remount at the same letter in the
    /// same pump, so "nothing is at the letter now" would be the wrong check).</summary>
    public static async Task ConfirmDrainAsync(RemountHarness h, string drive = OldDrive)
    {
        Assert.Equal(MountState.Draining, h.State(Key));
        var release = Here(h);
        h.Rclone.ConfirmUnmountAtCall(drive, h.Rclone.UnmountCount(drive) + 1);
        await StepUntilAsync(h, () => h.State(Key) != MountState.Draining, 30, "the drain's confirmation");

        var after = h.LogAfter(release).ToList();
        var firstUnmount = after.FindIndex(e => e == $"unmount|{drive}");
        var firstMount = after.FindIndex(e => e.StartsWith("mount|", StringComparison.Ordinal));
        Assert.True(firstUnmount >= 0, $"the drain left Draining without unmounting {drive}.{Environment.NewLine}{h.Log.Dump()}");
        Assert.True(
            firstMount < 0 || firstUnmount < firstMount,
            $"a mount was sent before the drain's confirming unmount of {drive}.{Environment.NewLine}{h.Log.Dump()}");
    }

    /// <summary>Steps the fake clock one second at a time, pumping the supervisor after each step, until
    /// <paramref name="done"/> holds or <paramref name="maxSeconds"/> have passed (then fails).</summary>
    public static async Task StepUntilAsync(RemountHarness h, Func<bool> done, int maxSeconds, string what)
    {
        for (var i = 0; i < maxSeconds && !done(); i++)
        {
            h.Time.Advance(TimeSpan.FromSeconds(1));
            await h.Supervisor.DrainAsync();
        }

        Assert.True(done(), $"{what} did not happen within {maxSeconds} s.{Environment.NewLine}{h.TransitionDump()}");
    }

    /// <summary>Steps the fake clock <paramref name="seconds"/> one second at a time, pumping after each.</summary>
    public static async Task StepSecondsAsync(RemountHarness h, int seconds)
    {
        for (var i = 0; i < seconds; i++)
        {
            h.Time.Advance(TimeSpan.FromSeconds(1));
            await h.Supervisor.DrainAsync();
        }
    }

    public static int Here(RemountHarness h) => h.Log.Entries.Count - 1;

    /// <summary>
    /// §4 rule 4 and the "only when the drain confirms" rule, checked while the drain is still open: since
    /// <paramref name="from"/>, no <c>mount/mount</c> at all, and every <c>mount/unmount</c> named the letter
    /// that is actually mounted (<see cref="OldDrive"/>), never a newly configured one.
    /// </summary>
    public static void AssertDrainTouchedOnlyTheMountedDrive(RemountHarness h, int from)
    {
        var after = h.LogAfter(from);
        Assert.DoesNotContain(after, e => e.StartsWith("mount|", StringComparison.Ordinal));
        var unmounts = after.Where(e => e.StartsWith("unmount|", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(unmounts);
        Assert.All(unmounts, e => Assert.Equal($"unmount|{OldDrive}", e));
        Assert.NotNull(h.Rclone.FsAt(OldDrive));
    }

    /// <summary>Invariant I1 / §4 rules 1-2: delegates to
    /// <see cref="UnparkAndRepairEnd.UnparkSpec.AssertEveryMountPrecededByPassingDeepProbe"/>.</summary>
    public static void AssertEveryMountPrecededByPassingDeepProbe(
        Fakes.SupervisorCallLog log, string hostKey, string drive, int fromIndex) =>
        UnparkAndRepairEnd.UnparkSpec.AssertEveryMountPrecededByPassingDeepProbe(log, hostKey, drive, fromIndex);

    /// <summary><c>mount/mount</c> calls at any letter since <paramref name="from"/>.</summary>
    public static int AnyMountCallsAfter(RemountHarness h, int from) =>
        h.LogAfter(from).Count(e => e.StartsWith("mount|", StringComparison.Ordinal));

    /// <summary>Invariant I1 / §4 rule 1 on the transition log: <c>Mounting</c> entered only from <c>Ready</c>.</summary>
    public static void AssertMountingOnlyFromReady(RemountHarness h) =>
        Assert.DoesNotContain(h.Transitions(Key), t => t.To == MountState.Mounting && t.From != MountState.Ready);

    /// <summary>The ending every "supervised again" test expects of the snapshot.</summary>
    public static void AssertSupervised(HostMountSnapshot s, string drive, string why)
    {
        Assert.True(s.AdministrativelyEnabled, $"{why}: the host must be administratively enabled (state {s.State})");
        Assert.NotEqual(MountState.Disabled, s.State);
        Assert.Equal(drive, s.Drive);
    }
}

/// <summary>A harness whose host <see cref="EditsDuringDrainSpec.Key"/> is held in <see cref="MountState.Draining"/>.</summary>
/// <param name="H">The harness.</param>
/// <param name="Current">The host's definition as of the drain's start (for a config-change drain, the edited
/// one), to derive later edits from.</param>
/// <param name="DrainStart">Call-log index just before the drain began.</param>
internal sealed record DrainingHost(RemountHarness H, HostConfig Current, int DrainStart);
