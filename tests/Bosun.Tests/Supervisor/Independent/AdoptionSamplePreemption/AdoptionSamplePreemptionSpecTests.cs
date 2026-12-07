using Bosun.Rclone;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Independent.SuspendPreempt;
using Bosun.Tests.Supervisor.Support;
using static Bosun.Tests.Supervisor.Independent.AdoptionSamplePreemption.AdoptionSampleSpec;
using static Bosun.Tests.Supervisor.Independent.SuspendBaselineAndRepairStop.BaselineSpec;

namespace Bosun.Tests.Supervisor.Independent.AdoptionSamplePreemption;

/// <summary>
/// bs-5ga.4: a suspend preempts the VFS sample startup adoption takes of a mount that survived a crash. Written
/// from ADR-023's amendment of 2026-12-06 and, through it, the bs-5ga.3 amendment ("the same path as the
/// post-mount baseline above"), and docs/ARCHITECTURE.md §4 rules 5, 7 and 9a and §6, not from the
/// implementation. Invariants: I8 (a suspend is not kept waiting behind a hung rcd, and every drive is off before
/// sleep), I2 (a preempted sample is not a failure), I1 (nothing mounts between the suspend and the resume).
/// </summary>
/// <remarks>
/// The spec quotes these tests rest on:
/// <list type="bullet">
/// <item>"It now goes through the same path as the post-mount baseline above: skipped if a suspend is already
/// pending, cancelled if one arrives while it is in flight, and a cancelled sample is 'no baseline taken', not a
/// failed poll. The adopted host stays <c>Mounted</c> and the suspend, queued behind startup, drains it with
/// <c>DrainCause.Suspend</c>. Nothing else about adoption changes." (ADR-023 amendment bs-5ga.4)</item>
/// <item>"no baseline, no <c>UploadFailureCount</c>, no <c>VfsPollFaultLogged</c>, no idle-clock restart, no
/// counter, no backoff, no warning (one Information line) ... Only a suspend preempts the sample; a sample that
/// fails any other way is the failed poll it always was." (ADR-023 amendment bs-5ga.3)</item>
/// <item>"A mount Bosun finds already running at startup is sampled and idle-unmounted like one it made itself."
/// (§4 rule 7, "An adopted mount")</item>
/// </list>
/// </remarks>
public sealed class AdoptionSamplePreemptionSpecTests
{
    private const string Key = "archive";
    private const string Drive = "Q:";

    private static PreemptSpecHarness OneSurvivingOnDemandMount() => WithSurvivingMounts([OnDemand(Key, Drive)]);

    /// <summary>
    /// <b>Protects:</b> I8 and the bs-5ga.4 amendment, for each of the adoption sample's two calls: a suspend
    /// arriving while the call is in flight cancels it, does not wait for it, and the adopted host is drained as
    /// <c>Suspend</c> and is off before sleep.
    /// <b>Catches:</b> the adoption sample left on the old, unpreemptible path (the defect bs-5ga.4 fixed): the
    /// suspend, queued behind startup, waits for the hung <c>vfs/list</c> or <c>vfs/stats</c> for a whole probe
    /// timeout, here forever, so the guard fails. Also a cancellation that reaches only one of the two calls.
    /// </summary>
    [Theory]
    [InlineData("vfslist")]
    [InlineData("vfsstats")]
    public async Task A_suspend_during_the_adoption_sample_cancels_it_and_drains_the_adopted_host_as_Suspend(string operation)
    {
        var h = OneSurvivingOnDemandMount();

        // Fails on the helper's guard if the suspend waited for the held call, which nothing else releases.
        await StartWithSuspendDuringAdoptionSampleAsync(h, operation);

        AssertAdopted(h, Key, Drive);
        Assert.Equal([DrainCause.Suspend], h.DrainCauses(Key));
        Assert.Equal(MountState.Disabled, h.State(Key));
        Assert.False(h.IsMountedInRclone(Drive), "the adopted drive is still mounted after the suspend (I8)");
        Assert.Empty(h.Errors);
    }

    /// <summary>
    /// <b>Protects:</b> "a cancelled sample is 'no baseline taken', not a failed poll": no warning, whichever way
    /// the cancelled call ends (the production rc client's <see cref="OperationCanceledException"/>, an explicit
    /// throw, or a real answer that arrives after the token was cancelled).
    /// <b>Catches:</b> the cancellation caught by the sample's ordinary failure handler, which logs rule 7's
    /// poll-fault warning every time the machine sleeps during a startup with a surviving mount; or a check on the
    /// outcome rather than the token. <see cref="An_adoption_sample_that_fails_for_any_other_reason_is_still_a_failed_poll_and_warns_once"/>
    /// shows the same call failing for a non-suspend reason does warn, so this is not vacuous.
    /// </summary>
    [Theory]
    [InlineData("vfslist", OnCancel.LikeProduction)]
    [InlineData("vfsstats", OnCancel.LikeProduction)]
    [InlineData("vfsstats", OnCancel.Throw)]
    [InlineData("vfsstats", OnCancel.Ignore)]
    public async Task A_preempted_adoption_sample_logs_no_warning(string operation, OnCancel onCancel)
    {
        var h = OneSurvivingOnDemandMount();

        var (_, _, mark) = await StartWithSuspendDuringAdoptionSampleAsync(h, operation, onCancel);

        var warnings = WarningsSince(h, mark);
        Assert.True(
            warnings.Count == 0,
            $"a suspend that cancelled the adoption sample produced Warning-or-above log lines:{Environment.NewLine}{Describe(warnings)}");
    }

    /// <summary>
    /// <b>Protects:</b> "Nothing else about adoption changes": the preemption ends the SAMPLE, not startup.
    /// <c>StartAsync</c> completes successfully, nothing reaches the channel's catch-all, and the other configured
    /// host (a persistent host with nothing mounted, which rule 5 keeps <c>Disabled</c> while the suspend is
    /// pending) comes up at the resume by its tier.
    /// <b>Catches:</b> the sample's <see cref="OperationCanceledException"/> escaping adoption: <c>StartAsync</c>
    /// faults or is cancelled (a crash-recovery startup reported as failed because the machine slept during it),
    /// or the exception is logged at Error by the channel's catch-all.
    /// </summary>
    [Fact]
    public async Task A_preempted_adoption_sample_does_not_fault_startup_and_the_other_host_comes_up_at_resume()
    {
        var h = WithSurvivingMounts([OnDemand(Key, Drive)], HostFixtures.Persistent("always", probeIntervalSeconds: 60, drive: "P:"));

        var (start, _, _) = await StartWithSuspendDuringAdoptionSampleAsync(h, "vfsstats");

        await start; // rethrows the escaped exception, if any, with its own message
        Assert.True(start.IsCompletedSuccessfully);
        Assert.Empty(h.Errors);

        await h.ResumeAsync();
        Assert.Equal(MountState.Mounted, h.State("always"));
    }

    /// <summary>
    /// <b>Protects:</b> I1 and I8 around the preemption during startup: from the suspend's arrival until the resume,
    /// nothing enters <c>Mounting</c> and no <c>mount/mount</c> is sent, neither for the adopted host (drained) nor
    /// for a persistent host startup reaches after the preemption (rule 5: an enable that finds a suspend pending
    /// returns before <c>Probing</c>, and the combined gate refuses <c>Mounting</c>).
    /// <b>Catches:</b> a preempted adoption sample that leaves the host looking un-mounted or failed, so the drain's
    /// completion re-enables and remounts it while the machine is going to sleep; or the rest of startup mounting
    /// through the pending suspend once the preempted sample has returned.
    /// </summary>
    [Fact]
    public async Task Nothing_mounts_after_a_preempted_adoption_sample_until_the_resume()
    {
        var h = WithSurvivingMounts([OnDemand(Key, Drive)], HostFixtures.Persistent("always", probeIntervalSeconds: 60, drive: "P:"));

        await StartWithSuspendDuringAdoptionSampleAsync(h, "vfsstats");
        await h.AdvanceSecondsAsync(30);

        Assert.Equal(0, MountingEntries(h));
        Assert.Equal(0, h.TotalMountCalls);
        Assert.False(h.IsMountedInRclone(Drive));
        Assert.False(h.IsMountedInRclone("P:"));
    }

    /// <summary>
    /// <b>Protects:</b> "skipped if a suspend is already pending": the suspend arrives while startup's own
    /// <c>mount/listmounts</c> is in flight, before adoption has begun. Adoption still happens (nothing else about
    /// it changes), but its sample makes no <c>vfs/*</c> call at all, and the suspend drains the host.
    /// <b>Catches:</b> the adoption sample started regardless of a pending suspend. Against a hung rcd that is a
    /// wait the suspend sits behind; if the preemption source were published only after the suspend's prologue had
    /// run, nothing would ever cancel it.
    /// </summary>
    [Fact]
    public async Task A_suspend_pending_before_the_adoption_sample_starts_skips_it_entirely()
    {
        var h = OneSurvivingOnDemandMount();
        var listHold = h.HRclone.HoldNext(OnCancel.Ignore, "listmounts");
        var start = h.Supervisor.StartAsync();
        var pump = h.StartPump();
        await PreemptSpecHarness.ArrivedAsync(listHold, "startup's mount/listmounts");

        var suspend = SuspendCaller.Call(h.Supervisor);
        listHold.Release();
        await h.FinishAsync(pump, "startup or the suspend never finished", suspend, start);
        await start;

        AssertAdopted(h, Key, Drive);
        Assert.Equal(0, SampleCalls(h));
        Assert.Equal([DrainCause.Suspend], h.DrainCauses(Key));
        Assert.False(h.IsMountedInRclone(Drive));
        Assert.Empty(h.Errors);
    }

    /// <summary>
    /// <b>Protects:</b> "the suspend ... drains it" after a sample preempted in its FIRST call: the sample is over
    /// and does not go on to its second call.
    /// <b>Catches:</b> a cancelled <c>vfs/list</c> caught and followed by <c>vfs/stats</c> anyway, which against a
    /// hung rcd is a second wait the suspend sits behind.
    /// </summary>
    [Fact]
    public async Task An_adoption_sample_preempted_in_vfs_list_never_goes_on_to_call_vfs_stats()
    {
        var h = OneSurvivingOnDemandMount();

        await StartWithSuspendDuringAdoptionSampleAsync(h, "vfslist");

        Assert.Equal(1, h.HRclone.Count("vfslist"));
        Assert.Equal(0, h.HRclone.Count("vfsstats"));
    }

    /// <summary>
    /// <b>Protects:</b> "skipped if a suspend is already pending", applied host by host: with two surviving mounts,
    /// a suspend during the first host's sample also means the second host's sample, which would start after the
    /// suspend arrived, is skipped. The second host is still adopted, and both are drained as <c>Suspend</c>.
    /// <b>Catches:</b> a preemption that cancels the one sample in flight but lets adoption go on sampling the
    /// remaining hosts while the suspend waits behind startup: one more hung <c>vfs/*</c> call per surviving mount.
    /// </summary>
    [Fact]
    public async Task A_suspend_during_one_adoption_sample_skips_the_samples_of_the_hosts_adopted_after_it()
    {
        var h = WithSurvivingMounts([OnDemand("first", "Q:"), OnDemand("second", "R:")]);

        await StartWithSuspendDuringAdoptionSampleAsync(h, "vfslist");

        AssertAdopted(h, "first", "Q:");
        AssertAdopted(h, "second", "R:");
        Assert.Equal(1, h.HRclone.Count("vfslist"));
        Assert.Equal(0, h.HRclone.Count("vfsstats", FsOf("second")));
        Assert.Equal([DrainCause.Suspend], h.DrainCauses("first"));
        Assert.Equal([DrainCause.Suspend], h.DrainCauses("second"));
        Assert.False(h.IsMountedInRclone("Q:"));
        Assert.False(h.IsMountedInRclone("R:"));
        Assert.Empty(h.Errors);
    }

    /// <summary>
    /// <b>Protects:</b> the preemption source is per sample during adoption too: with two surviving mounts, the
    /// first host's sample completes normally and a suspend during the SECOND host's sample cancels that one.
    /// <b>Catches:</b> a source published once per startup (the first sample's, already finished and disposed, is
    /// what the suspend's prologue finds), so the suspend waits for the second host's hung call.
    /// </summary>
    [Fact]
    public async Task A_suspend_during_the_second_adoption_sample_cancels_it_after_the_first_completed_normally()
    {
        var h = WithSurvivingMounts([OnDemand("first", "Q:"), OnDemand("second", "R:")]);
        var hold = h.HRclone.HoldNextAt(OnCancel.LikeProduction, "vfsstats", FsOf("second"));
        var start = h.Supervisor.StartAsync();
        var pump = h.StartPump();
        await PreemptSpecHarness.ArrivedAsync(hold, "the second adopted host's vfs/stats");
        Assert.True(
            h.HRclone.Count("vfsstats", FsOf("first")) == 1,
            "setup: the first adopted host's sample had not completed before the second's (adoption order is not the listmounts order)");
        var mark = h.Logger.Entries.Count;

        var suspend = SuspendCaller.Call(h.Supervisor);
        AssertSuspendCancelled(hold, "the second adopted host's sample");
        await h.FinishAsync(pump, "the suspend waited for the second adopted host's hung sample", suspend, start);
        await start;

        Assert.Equal([DrainCause.Suspend], h.DrainCauses("first"));
        Assert.Equal([DrainCause.Suspend], h.DrainCauses("second"));
        Assert.False(h.IsMountedInRclone("Q:"));
        Assert.False(h.IsMountedInRclone("R:"));
        Assert.Empty(WarningsSince(h, mark));
        Assert.Empty(h.Errors);
    }

    /// <summary>
    /// <b>Protects:</b> "Only a suspend preempts the sample; a sample that fails any other way is the failed poll it
    /// always was", for the adoption sample: an rc error from <c>vfs/stats</c> logs the poll-fault warning, once;
    /// the adopted host stays <c>Mounted</c> (a failed poll is not a mount failure); and rule 7 fails closed: with
    /// no baseline, the clock at adoption + 30 s takes one and waits one more period, so the idle drive unmounts at
    /// + 60 s, never at + 30 s.
    /// <b>Catches:</b> the bs-5ga.4 change over-reaching, so that an ordinary rc error during adoption is silently
    /// treated as "preempted" (no warning), or is recorded as a baseline (unmount at + 30 s on nothing). Also
    /// anchors <see cref="A_preempted_adoption_sample_logs_no_warning"/>.
    /// </summary>
    [Fact]
    public async Task An_adoption_sample_that_fails_for_any_other_reason_is_still_a_failed_poll_and_warns_once()
    {
        var h = OneSurvivingOnDemandMount();
        var hold = h.HRclone.HoldNext(OnCancel.LikeProduction, "vfsstats");
        var start = h.Supervisor.StartAsync();
        var pump = h.StartPump();
        await PreemptSpecHarness.ArrivedAsync(hold, "the adoption sample's vfs/stats");
        var mark = h.Logger.Entries.Count;

        hold.Fail(new RcloneRcException("vfs/stats", 500, "rcd answered with an error"));
        await h.FinishAsync(pump, "startup never finished", start);
        await start;

        AssertAdopted(h, Key, Drive);
        Assert.Equal(MountState.Mounted, h.State(Key));
        var warnings = WarningsSince(h, mark);
        Assert.True(
            warnings.Count == 1,
            $"expected the failed adoption sample to warn exactly once:{Environment.NewLine}{Describe(warnings)}");

        var adoptedAt = LastMountedAt(h, Key);
        await h.AdvanceSecondsAsync(IdleSeconds + 5);
        Assert.Empty(DrainTimes(h, Key, DrainCause.IdleTimeout));
        Assert.True(h.IsMountedInRclone(Drive), "unmounted on the first clock although no baseline had been taken (rule 7 fails closed)");

        await h.AdvanceSecondsAsync((2 * IdleSeconds) + 2 - (IdleSeconds + 5)); // to adoption + 62 s
        var drains = DrainTimes(h, Key, DrainCause.IdleTimeout);
        Assert.True(drains.Count == 1, $"expected one idle unmount by adoption + {(2 * IdleSeconds) + 2}s:{Environment.NewLine}{Dump(h, Key)}");
        Assert.InRange((drains[0] - adoptedAt).TotalSeconds, 2 * IdleSeconds, (2 * IdleSeconds) + 1);
        Assert.Empty(h.Errors);
    }

    /// <summary>
    /// <b>Protects:</b> the control: with no suspend, adoption still takes its baseline sample (rule 7, "An adopted
    /// mount ... is sampled and idle-unmounted like one it made itself"), so the idle adopted drive unmounts at
    /// adoption + 30 s, not + 60 s.
    /// <b>Catches:</b> the fix over-reaching into "never sample at adoption" (for example a pending-suspend check
    /// that reads true when no suspend has happened, or a source born cancelled): the baseline is lost and every
    /// adopted idle drive stays up one idle period too long.
    /// </summary>
    [Fact]
    public async Task Without_a_suspend_adoption_takes_its_baseline_and_the_idle_drive_unmounts_on_time()
    {
        var h = OneSurvivingOnDemandMount();

        await h.StartAsync();

        AssertAdopted(h, Key, Drive);
        Assert.Equal(MountState.Mounted, h.State(Key));
        Assert.Equal(1, h.HRclone.Count("vfslist"));
        Assert.Equal(1, h.HRclone.Count("vfsstats", FsOf(Key)));

        var adoptedAt = LastMountedAt(h, Key);
        await h.AdvanceSecondsAsync(IdleSeconds - 1);
        Assert.Empty(DrainTimes(h, Key, DrainCause.IdleTimeout));

        await h.AdvanceSecondsAsync(3);
        var drains = DrainTimes(h, Key, DrainCause.IdleTimeout);
        Assert.True(drains.Count == 1, $"the adopted idle drive did not unmount at adoption + {IdleSeconds}s:{Environment.NewLine}{Dump(h, Key)}");
        Assert.InRange((drains[0] - adoptedAt).TotalSeconds, IdleSeconds, IdleSeconds + 1);
        Assert.Empty(h.Errors);
    }

    /// <summary>
    /// <b>Protects:</b> rule 7's "Only on-demand hosts with <c>idle_unmount_seconds &gt; 0</c> are polled at all",
    /// at adoption: an adopted persistent mount and an adopted on-demand mount with no idle timeout take no sample.
    /// <b>Catches:</b> routing adoption through the baseline path in a way that samples every adopted mount, which
    /// for a persistent drive is a <c>vfs/*</c> call at every startup (and something new for a suspend to wait on).
    /// </summary>
    [Fact]
    public async Task Adopted_mounts_that_are_never_idle_unmounted_take_no_sample()
    {
        var h = WithSurvivingMounts(
            [HostFixtures.Persistent("always", probeIntervalSeconds: 60, drive: "P:"), OnDemand("noidle", "N:", idleSeconds: 0)]);

        await h.StartAsync();

        AssertAdopted(h, "always", "P:");
        AssertAdopted(h, "noidle", "N:");
        Assert.Equal(0, SampleCalls(h));
        Assert.Empty(h.Errors);
    }

    /// <summary>
    /// <b>Protects:</b> ADR-023 decision 2 for the adoption sample: the suspend requests the cancellation with
    /// <c>CancelAsync</c>, so the sample's cancellation callbacks never run inline on the suspend caller's thread
    /// (in production, <c>SystemEvents</c>' single notification thread).
    /// <b>Catches:</b> a separate cancellation path for the adoption sample that calls <c>Cancel()</c>, which runs
    /// the rc call's unwinding on the notification thread.
    /// </summary>
    [Fact]
    public async Task The_adoption_sample_is_cancelled_without_running_its_callbacks_on_the_suspend_callers_thread()
    {
        var h = OneSurvivingOnDemandMount();

        var (_, hold, _) = await StartWithSuspendDuringAdoptionSampleAsync(h, "vfsstats");

        Assert.False(hold.CancelCallbackRanInsideSuspendCall, "the adoption sample's cancellation callbacks ran inline inside SuspendAsync");
    }

    /// <summary>
    /// <b>Protects:</b> rule 9a and rule 7 after a preempted adoption sample: the adopted on-demand host was
    /// <c>Mounted</c> when the suspend arrived, so the suspend notes it and resume remounts it (through the deep
    /// probe and <c>Ready -&gt; Mounting</c>, I1); that remount takes its own baseline, so the idle drive unmounts at
    /// remount + 30 s.
    /// <b>Catches:</b> state the preempted adoption sample leaves behind: a preemption source left published and
    /// cancelled (every later baseline is "preempted" at once, so the remount idles out at + 60 s), a stale
    /// "no baseline" flag that survives the drain, or the host left looking failed so 9a drops it.
    /// </summary>
    [Fact]
    public async Task After_a_preempted_adoption_sample_resume_remounts_the_host_and_its_baseline_is_taken()
    {
        var h = OneSurvivingOnDemandMount();
        await StartWithSuspendDuringAdoptionSampleAsync(h, "vfsstats");
        var statsBefore = h.HRclone.Count("vfsstats");

        await h.ResumeAsync();

        Assert.True(
            h.State(Key) == MountState.Mounted,
            $"rule 9a: the adopted on-demand host the suspend drained was not remounted at resume:{Environment.NewLine}{Dump(h, Key)}");
        Assert.Equal(1, h.MountCalls(Drive));
        Assert.True(h.HRclone.Count("vfsstats") > statsBefore, "the remount took no baseline sample");

        var remountedAt = LastMountedAt(h, Key);
        await h.AdvanceSecondsAsync(IdleSeconds - 1);
        Assert.Empty(DrainTimes(h, Key, DrainCause.IdleTimeout));

        await h.AdvanceSecondsAsync(3);
        var drains = DrainTimes(h, Key, DrainCause.IdleTimeout);
        Assert.True(drains.Count == 1, $"the remounted idle drive did not unmount at remount + {IdleSeconds}s:{Environment.NewLine}{Dump(h, Key)}");
        Assert.InRange((drains[0] - remountedAt).TotalSeconds, IdleSeconds, IdleSeconds + 1);
        Assert.Empty(h.Errors);
    }
}
