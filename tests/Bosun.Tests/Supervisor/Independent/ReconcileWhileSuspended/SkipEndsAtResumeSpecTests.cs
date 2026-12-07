using Bosun.Configuration;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Independent.RemountAfterResume;
using Bosun.Tests.Supervisor.Support;
using static Bosun.Tests.Supervisor.Independent.RemountAfterResume.RemountSpec;

namespace Bosun.Tests.Supervisor.Independent.ReconcileWhileSuspended;

/// <summary>
/// The bs-bx06 amendment's two edges: nothing is corrected while suspended (no rc call means no orphan
/// unmount and no <c>core/version</c>), and "the first tick after the resume runs as usual" (drift is
/// corrected, orphans are unmounted, and the ADR-022 <c>core/version</c>-then-sweep path still mounts a
/// waiting on-demand host). Written from ADR-023's amendment, ADR-022's amendment (bs-hrg) and ARCHITECTURE
/// §4 "Reconciliation", not from the implementation.
/// </summary>
/// <remarks>
/// Uses <see cref="RemountHarness"/>: in-memory rclone and probe doubles that write every call to one ordered
/// log, and a fake clock. Lines this file adds itself start with <c>MARK|</c>. No real drive letter, rcd,
/// WinFsp or host is reachable.
/// </remarks>
public sealed class SkipEndsAtResumeSpecTests
{
    private const string PersistentKey = "prod";
    private const string PersistentDrive = "P:";
    private const string ArchiveKey = "archive";
    private const string ArchiveDrive = "Q:";
    private const string ArchiveFs = "bosun-archive:/srv/share";

    private static BosunConfig PersistentAndOnDemand() => HostFixtures.Build(
        HostFixtures.Global(),
        HostFixtures.Persistent(PersistentKey, probeIntervalSeconds: 0, drive: PersistentDrive),
        HostFixtures.OnDemand(ArchiveKey, drive: ArchiveDrive));

    private static IReadOnlyList<string> RcLinesAfter(RemountHarness h, int from) =>
        h.LogAfter(from).Where(e => e.StartsWith("listmounts|", StringComparison.Ordinal)
            || e.StartsWith("version|", StringComparison.Ordinal)
            || e.StartsWith("unmount|", StringComparison.Ordinal)
            || e.StartsWith("mount|", StringComparison.Ordinal)).ToList();

    /// <summary>
    /// <b>Protects:</b> both halves at once, on an orphan (a mount rclone lists for a host Bosun does not
    /// believe mounted): while suspended it is left alone, because the tick makes no rc call; after the
    /// resume it is unmounted (by the resume's re-derivation or by the first tick after it; the spec allows
    /// either, so this test does not pick).
    /// <b>Catches:</b> a reconciliation that still runs while suspended (it would unmount the orphan during the
    /// window); and a skip that outlives the resume, so the orphan is never cleared.
    /// </summary>
    [Fact]
    public async Task An_orphan_that_appears_while_suspended_is_left_until_the_resume_and_unmounted_after_it()
    {
        var h = new RemountHarness(PersistentAndOnDemand());
        await h.StartAsync();
        Assert.Equal(MountState.Mounted, h.State(PersistentKey));
        Assert.Equal(MountState.Ready, h.State(ArchiveKey));

        await h.SuspendAsync();
        h.Log.Record("MARK|suspended");
        h.Rclone.SeedMount(ArchiveDrive, ArchiveFs);

        await h.AdvanceAsync(TimeSpan.FromMinutes(10));

        Assert.Equal(0, h.Rclone.UnmountCount(ArchiveDrive));
        Assert.NotNull(h.Rclone.FsAt(ArchiveDrive));
        Assert.Empty(RcLinesAfter(h, h.LastMarkIndex("MARK|suspended")));

        await h.ResumeAsync();
        await h.AdvanceSecondsAsync(31);

        Assert.Null(h.Rclone.FsAt(ArchiveDrive));
        Assert.True(h.Rclone.UnmountCount(ArchiveDrive) >= 1);
        Assert.Equal(MountState.Ready, h.State(ArchiveKey));
        Assert.Equal(0, h.Rclone.MountCount(ArchiveDrive));
    }

    /// <summary>
    /// <b>Protects:</b> "the first tick after resume runs as usual", isolated from the resume's own
    /// re-derivation: drift that appears AFTER the resume has finished (a lost mount and an orphan) is
    /// corrected by the next periodic tick, as before any suspend.
    /// <b>Catches:</b> a skip keyed on state the resume does not reset (the periodic reconciliation silently
    /// dead after the first sleep of the session); a reconciliation timer disposed and not re-armed across
    /// the suspend.
    /// </summary>
    [Fact]
    public async Task After_the_resume_the_periodic_tick_corrects_drift_again()
    {
        var h = new RemountHarness(PersistentAndOnDemand());
        await h.StartAsync();
        await h.SuspendAsync();
        await h.AdvanceAsync(TimeSpan.FromMinutes(5));
        await h.ResumeAsync();
        Assert.Equal(MountState.Mounted, h.State(PersistentKey));
        var persistentMounts = h.Rclone.MountCount(PersistentDrive);
        var persistentUnmounts = h.Rclone.UnmountCount(PersistentDrive);
        var archiveUnmounts = h.Rclone.UnmountCount(ArchiveDrive);

        h.Rclone.DropMountSilently(PersistentDrive);   // rclone lost one we believe in
        h.Rclone.SeedMount(ArchiveDrive, ArchiveFs);   // and gained one we do not
        await h.AdvanceSecondsAsync(31);

        Assert.True(h.Rclone.UnmountCount(ArchiveDrive) > archiveUnmounts, "the orphan was not unmounted after the resume");
        Assert.Null(h.Rclone.FsAt(ArchiveDrive));
        Assert.True(
            h.Rclone.UnmountCount(PersistentDrive) > persistentUnmounts || h.Rclone.MountCount(PersistentDrive) > persistentMounts,
            "the lost persistent mount was not noticed after the resume");
    }

    /// <summary>
    /// <b>Protects:</b> the amendment's <c>core/version</c> clause and its far edge. Set-up (ADR-022 amendment,
    /// bs-hrg): rcd failed ADR-017's gate at a resume, so an on-demand host's remount record waits and the
    /// tick spends a <c>core/version</c> per tick on it (checked first, so the rest is meaningful). Then a
    /// second sleep: for its whole length there is no <c>core/version</c> and no <c>mount/listmounts</c>,
    /// although rcd would now answer. After the next resume (whose own gate fails again), the first tick asks
    /// <c>core/version</c>, gets an answer, and the sweep mounts the host, deep probe first (I1).
    /// <b>Catches:</b> a tick that still spends <c>core/version</c> while suspended (the clause the bs-bx06
    /// fix adds); a skip that loses the remount record or the "rcd not answering" memory, so the waiting host
    /// is never remounted after the resume; and a deferred remount without a passing deep probe.
    /// </summary>
    [Fact]
    public async Task A_waiting_remount_record_costs_no_core_version_while_suspended_and_the_tick_sweeps_it_after_resume()
    {
        var h = await UserMountedOnDemandAsync();
        await h.SuspendAsync();
        h.Rc.VersionFails = true;
        await h.ResumeAsync();
        Assert.Equal(MountState.Ready, h.State(OnDemandKey));
        Assert.Equal(0, MountsAfter(h, OnDemandDrive, h.LastMarkIndex("MARK|resume")));

        // Precondition: awake, the tick is spending core/version on the waiting record.
        var versions = h.Rc.VersionCalls;
        await h.AdvanceSecondsAsync(31);
        Assert.True(h.Rc.VersionCalls > versions, "test set-up: the tick should be asking core/version while the record waits");
        Assert.Equal(MountState.Ready, h.State(OnDemandKey));

        await h.SuspendAsync();
        h.Log.Record("MARK|suspended");
        h.Rc.VersionFails = false;
        await h.AdvanceAsync(TimeSpan.FromMinutes(15));

        var window = RcLinesAfter(h, h.LastMarkIndex("MARK|suspended"));
        Assert.True(window.Count == 0,
            "rc calls while suspended:" + Environment.NewLine + string.Join(Environment.NewLine, window));

        h.Rc.VersionFails = true;
        await h.ResumeAsync();
        var resumeMark = h.LastMarkIndex("MARK|resume");
        Assert.Equal(MountState.Ready, h.State(OnDemandKey));
        Assert.Equal(0, MountsAfter(h, OnDemandDrive, resumeMark));

        h.Rc.VersionFails = false;
        await h.AdvanceSecondsAsync(31);

        Assert.Equal(MountState.Mounted, h.State(OnDemandKey));
        Assert.Equal(1, MountsAfter(h, OnDemandDrive, resumeMark));
        var afterResume = h.LogAfter(resumeMark).ToList();
        var firstAnswer = afterResume.IndexOf("version|ok");
        var mount = afterResume.FindIndex(e => e.StartsWith($"mount|{OnDemandDrive}", StringComparison.Ordinal));
        Assert.True(firstAnswer >= 0 && firstAnswer < mount,
            "the deferred remount was not preceded by a core/version answer:" + Environment.NewLine + h.Log.Dump());
        AssertEveryMountPrecededByPassingDeepProbe(h, OnDemandKey, OnDemandDrive, resumeMark);
    }
}
