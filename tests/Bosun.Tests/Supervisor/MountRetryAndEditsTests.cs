using Bosun.Configuration;
using Bosun.Rclone;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor;

/// <summary>
/// bs-nhvs: what a host that is <c>Disabled</c> and waiting out a mount-retry pause does when the world changes
/// under it (a config edit, a network change, a resume, its removal), and the smaller defects found with it.
/// Mount safety (I1, I8) is unchanged: every retry here is an enable, which probes first, and the mount that
/// follows deep-probes first.
/// </summary>
/// <remarks>Fakes and the fake clock only. The ladder is 5, 15, 30 seconds. A fake mount fails once and is
/// then healthy, so each failure is armed by hand.</remarks>
public sealed class MountRetryAndEditsTests
{
    private static readonly RcloneRcException Refused = new("mount/mount", 500, "rc call to 'mount/mount' failed: refused");

    private static BosunConfig Config(params HostConfig[] hosts) =>
        HostFixtures.Build(HostFixtures.Global(backoffSeconds: [5, 15, 30], suspendUnmountTimeoutSeconds: 3), hosts);

    private static void FailNextMount(SupervisorHarness h, string drive = "P:") => h.Rclone.MakeMountFail(drive, Refused);

    /// <summary>prod has failed to mount twice: Disabled, enabled, and paced at the second rung (15 s).</summary>
    private static async Task<SupervisorHarness> FailedTwiceAsync(params HostConfig[] others)
    {
        var h = new SupervisorHarness(Config([HostFixtures.Persistent("prod", drive: "P:"), .. others]));
        FailNextMount(h);
        await h.StartAsync();
        FailNextMount(h);
        await h.AdvanceAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(MountState.Disabled, h.Snapshot("prod").State);
        Assert.Equal(2, h.Rclone.MountCalls.Count);
        return h;
    }

    private static Task EditAsync(SupervisorHarness h, params HostConfig[] hosts) =>
        h.RunAsync(() => h.Supervisor.ConfigChangedAsync(Config(hosts)));

    // ------------------------------------------------------------------------------------------
    // EnableHostAsync acts only on a host that is still wanted and still the supervised object
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Protects:</b> a host removed from config is never probed or mounted again. The repair's drain
    /// completes and queues the host's re-enable; the removal was queued before that re-enable, so it runs
    /// first, and the re-enable then finds the host gone. <b>Catches:</b> an enable that does not check that the
    /// host is still wanted: it probes and, being persistent, mounts a host nothing in config asks for.
    /// </summary>
    [Fact]
    public async Task A_re_enable_queued_before_the_host_was_removed_does_not_run_on_the_removed_host()
    {
        var prod = HostFixtures.Persistent("prod", drive: "P:");
        var h = new SupervisorHarness(Config(prod));
        await h.StartAsync();
        var shallowBefore = h.Probe.ShallowProbeCalls.Count;

        var repair = h.Supervisor.RepairAllAsync();
        var removal = h.Supervisor.ConfigChangedAsync(Config());
        await h.Supervisor.DrainAsync().WaitAsync(PreemptionHarness.Guard);
        await Task.WhenAll(repair, removal).WaitAsync(PreemptionHarness.Guard);

        Assert.DoesNotContain(h.Supervisor.GetSnapshot(), s => s.HostKey == "prod");
        Assert.Equal(shallowBefore, h.Probe.ShallowProbeCalls.Count);
        Assert.Single(h.Rclone.MountCalls);
    }

    /// <summary>
    /// <b>Protects:</b> the same when the key was put back as a NEW host before the old one's re-enable ran:
    /// the new runtime is the one that is supervised, and the old object must not act on its behalf.
    /// <b>Catches:</b> a check on the key alone.
    /// </summary>
    [Fact]
    public async Task A_re_enable_queued_for_the_old_runtime_does_not_run_once_the_key_belongs_to_a_new_one()
    {
        var prod = HostFixtures.Persistent("prod", drive: "P:");
        var h = new SupervisorHarness(Config(prod));
        await h.StartAsync();

        var repair = h.Supervisor.RepairAllAsync();
        var removal = h.Supervisor.ConfigChangedAsync(Config());
        var readded = h.Supervisor.ConfigChangedAsync(Config(prod));
        await h.Supervisor.DrainAsync().WaitAsync(PreemptionHarness.Guard);
        await Task.WhenAll(repair, removal, readded).WaitAsync(PreemptionHarness.Guard);

        Assert.Equal(MountState.Mounted, h.Snapshot("prod").State);
        Assert.Equal(2, h.Rclone.MountCalls.Count); // the first start's, and the new runtime's; not the old one's too
    }

    // ------------------------------------------------------------------------------------------
    // Mode none ends the pause
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Protects:</b> "off means off": a host set to mode none while it waits to retry a failed mount is never
    /// probed or mounted afterwards, however long the pause had left. <b>Catches:</b> a retry timer left armed
    /// by the edit (the log assertion), and an enable that does not check that the host is still enabled.
    /// </summary>
    [Theory]
    [InlineData(MountMode.Persistent)]
    [InlineData(MountMode.OnDemand)]
    public async Task Setting_a_host_waiting_to_retry_to_mode_none_cancels_the_retry(MountMode oldMode)
    {
        var host = oldMode == MountMode.Persistent
            ? HostFixtures.Persistent("prod", drive: "P:")
            : HostFixtures.OnDemand("prod", drive: "P:");
        var h = new SupervisorHarness(Config(host));
        await h.StartAsync();
        if (oldMode == MountMode.OnDemand)
        {
            FailNextMount(h);
            await h.RunAsync(() => h.Supervisor.RequestMountAsync("prod"));
        }
        else
        {
            // The persistent host mounted at the start: take that mount down by a failure of the next attempt.
            FailNextMount(h);
            await h.RunAsync(() => h.Supervisor.RepairAllAsync());
        }

        Assert.Equal(MountState.Disabled, h.Snapshot("prod").State);
        var shallowBefore = h.Probe.ShallowProbeCalls.Count;
        var mountsBefore = h.Rclone.MountCalls.Count;

        await EditAsync(h, HostFixtures.None("prod"));
        await h.AdvanceAsync(TimeSpan.FromMinutes(10));

        Assert.Equal(MountState.Disabled, h.Snapshot("prod").State);
        Assert.Equal(shallowBefore, h.Probe.ShallowProbeCalls.Count);
        Assert.Equal(mountsBefore, h.Rclone.MountCalls.Count);

        // The timer itself is gone, not merely refused when it fires: nothing reached the enable at all.
        Assert.DoesNotContain(h.Log.Entries, e => e.Message.Contains("no longer an enabled host", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------------------------------
    // A mount-affecting edit, a network change and a resume end the pause and reset the ladder
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Protects:</b> a corrected definition is tried at once. The pause was 15 s; the edit lands 1 s into it.
    /// The attempt goes through the ordinary enable: a shallow probe, then the deep probe, then the mount (I1).
    /// <b>Catches:</b> an edit that only swaps the definition and leaves the host waiting out the old pause.
    /// </summary>
    [Fact]
    public async Task A_mount_affecting_edit_retries_a_Disabled_host_at_once()
    {
        var h = await FailedTwiceAsync();
        await h.AdvanceAsync(TimeSpan.FromSeconds(1));
        var shallowBefore = h.Probe.ShallowProbeCalls.Count;
        var deepBefore = h.Probe.DeepProbeCalls.Count;

        await EditAsync(h, HostFixtures.Persistent("prod", drive: "R:"));

        Assert.Equal(MountState.Mounted, h.Snapshot("prod").State);
        Assert.Equal("R:", h.Snapshot("prod").Drive);
        Assert.Equal(shallowBefore + 1, h.Probe.ShallowProbeCalls.Count);
        Assert.Equal(deepBefore + 1, h.Probe.DeepProbeCalls.Count);
        Assert.Equal("R:", h.Rclone.MountCalls[^1].MountPoint);
    }

    /// <summary>
    /// <b>Protects:</b> the ladder starts again from the edit: a mount that fails right after it is retried after the
    /// first rung (5 s), not after the third (30 s). <b>Catches:</b> an edit that retries at once but keeps the
    /// ladder where it was.
    /// </summary>
    [Fact]
    public async Task A_retry_brought_forward_by_an_edit_starts_the_ladder_again()
    {
        var h = await FailedTwiceAsync();
        FailNextMount(h, "R:");

        await EditAsync(h, HostFixtures.Persistent("prod", drive: "R:"));
        Assert.Equal(MountState.Disabled, h.Snapshot("prod").State);
        var attempts = h.Rclone.MountCalls.Count;

        await h.AdvanceAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(attempts, h.Rclone.MountCalls.Count);
        await h.AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(attempts + 1, h.Rclone.MountCalls.Count);
        Assert.Equal(MountState.Mounted, h.Snapshot("prod").State);
    }

    /// <summary>
    /// <b>Protects:</b> an edit that is not mount-affecting (a display name) changes nothing about the pause: the
    /// host keeps waiting, the ladder stays where it was, and the retry comes when it was due.
    /// <b>Catches:</b> a retry-at-once that fires for every edit.
    /// </summary>
    [Fact]
    public async Task A_cosmetic_edit_leaves_the_pause_and_the_ladder_alone()
    {
        var h = await FailedTwiceAsync();
        var attempts = h.Rclone.MountCalls.Count;

        await EditAsync(h, HostFixtures.Persistent("prod", drive: "P:") with { DisplayName = "Production" });
        Assert.Equal(attempts, h.Rclone.MountCalls.Count);

        await h.AdvanceAsync(TimeSpan.FromSeconds(14));
        Assert.Equal(attempts, h.Rclone.MountCalls.Count);
        await h.AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(attempts + 1, h.Rclone.MountCalls.Count);
    }

    /// <summary>
    /// <b>Protects:</b> an edit that arrives while the failed mount is still draining is applied when the drain
    /// completes, and the retry that follows is immediate with the ladder reset, as for an edit that finds the
    /// host Disabled. <b>Catches:</b> a drain completion that paces a retry for a definition that has been replaced.
    /// </summary>
    [Fact]
    public async Task An_edit_that_lands_while_the_failed_mount_drains_is_tried_at_once_when_the_drain_ends()
    {
        // The failed mount's drain is held open: P: is listed by something that is not the host's own remote, and
        // the unmount does not clear it until the test lets go.
        var h = new SupervisorHarness(Config(HostFixtures.Persistent("prod", drive: "P:")));
        h.Rclone.SeedExistingMount("P:", "bosun-someone-else:/srv/share");
        h.Rclone.ConfirmUnmountAfterCall("P:", int.MaxValue);
        FailNextMount(h);
        await h.StartAsync();
        Assert.Equal(MountState.Draining, h.Snapshot("prod").State);

        await EditAsync(h, HostFixtures.Persistent("prod", drive: "R:"));
        Assert.Equal(MountState.Draining, h.Snapshot("prod").State);

        h.Rclone.SimulateMountLost("P:");
        await h.AdvanceAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(MountState.Mounted, h.Snapshot("prod").State);
        Assert.Equal("R:", h.Rclone.MountCalls[^1].MountPoint);
    }

    /// <summary>
    /// <b>Protects:</b> a network change cuts the pause short and resets the ladder. <b>Catches:</b> a network
    /// change that re-probes only Ready and Unreachable hosts.
    /// </summary>
    [Fact]
    public async Task A_network_change_retries_a_Disabled_host_at_once_and_resets_the_ladder()
    {
        var h = await FailedTwiceAsync();
        FailNextMount(h);
        var attempts = h.Rclone.MountCalls.Count;

        await h.RunAsync(() => h.Supervisor.NetworkChangedAsync());

        Assert.Equal(attempts + 1, h.Rclone.MountCalls.Count); // tried now, and failed again
        Assert.Equal(MountState.Disabled, h.Snapshot("prod").State);

        await h.AdvanceAsync(TimeSpan.FromSeconds(5)); // the FIRST rung, not the third
        Assert.Equal(attempts + 2, h.Rclone.MountCalls.Count);
        Assert.Equal(MountState.Mounted, h.Snapshot("prod").State);
    }

    /// <summary>
    /// <b>Protects:</b> I8. While the system is suspended nothing is probed or mounted, whatever event arrives:
    /// the retry-at-once is for a host waiting out a pause, not for one the suspend left Disabled for the resume.
    /// <b>Catches:</b> a network change that enables every Disabled host.
    /// </summary>
    [Fact]
    public async Task A_network_change_while_suspended_does_not_enable_a_Disabled_host()
    {
        var h = await FailedTwiceAsync();
        await h.RunAsync(() => h.Supervisor.SuspendAsync());
        var shallowBefore = h.Probe.ShallowProbeCalls.Count;
        var mountsBefore = h.Rclone.MountCalls.Count;

        await h.RunAsync(() => h.Supervisor.NetworkChangedAsync());

        Assert.Equal(shallowBefore, h.Probe.ShallowProbeCalls.Count);
        Assert.Equal(mountsBefore, h.Rclone.MountCalls.Count);
        Assert.Equal(MountState.Disabled, h.Snapshot("prod").State);
    }

    /// <summary>
    /// <b>Protects:</b> I8 for the edit: a mount-affecting edit while suspended is applied but nothing is probed
    /// or mounted; the resume enables the host. <b>Catches:</b> an edit that retries a Disabled host with no
    /// regard for a suspend.
    /// </summary>
    [Fact]
    public async Task A_mount_affecting_edit_while_suspended_applies_the_definition_and_waits_for_the_resume()
    {
        var h = await FailedTwiceAsync();
        await h.RunAsync(() => h.Supervisor.SuspendAsync());
        var shallowBefore = h.Probe.ShallowProbeCalls.Count;
        var mountsBefore = h.Rclone.MountCalls.Count;

        await EditAsync(h, HostFixtures.Persistent("prod", drive: "R:"));

        Assert.Equal(shallowBefore, h.Probe.ShallowProbeCalls.Count);
        Assert.Equal(mountsBefore, h.Rclone.MountCalls.Count);
        Assert.Equal("R:", h.Snapshot("prod").Drive);

        await h.RunAsync(() => h.Supervisor.ResumeAsync());
        Assert.Equal(MountState.Mounted, h.Snapshot("prod").State);
        Assert.Equal("R:", h.Rclone.MountCalls[^1].MountPoint);
    }

    /// <summary>
    /// <b>Protects:</b> the resume is a fresh start for the ladder. A mount that fails right after the resume is
    /// retried after the first rung. <b>Catches:</b> a resume that enables the host but leaves
    /// <c>MountRetryBackoff</c> at the rung the earlier failures reached.
    /// </summary>
    [Fact]
    public async Task A_resume_resets_the_mount_retry_ladder()
    {
        var h = await FailedTwiceAsync();
        await h.RunAsync(() => h.Supervisor.SuspendAsync());
        FailNextMount(h);
        var attempts = h.Rclone.MountCalls.Count;

        await h.RunAsync(() => h.Supervisor.ResumeAsync());
        Assert.Equal(attempts + 1, h.Rclone.MountCalls.Count);
        Assert.Equal(MountState.Disabled, h.Snapshot("prod").State);

        await h.AdvanceAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(attempts + 2, h.Rclone.MountCalls.Count);
        Assert.Equal(MountState.Mounted, h.Snapshot("prod").State);
    }

    // ------------------------------------------------------------------------------------------
    // A host held for a drive letter, then moved to a free one
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Protects:</b> a persistent host that was refused its mount because another host still drained its
    /// letter is mounted when an edit moves it to a free letter, instead of staying Ready for ever (the drain it
    /// waited for no longer concerns it). <b>Catches:</b> an edit that swaps the definition and re-probes, which
    /// does not re-run the auto-mount for a host that was already Ready.
    /// </summary>
    [Fact]
    public async Task A_host_held_for_a_draining_letter_mounts_when_it_is_moved_to_a_free_letter()
    {
        var alpha = HostFixtures.Persistent("alpha", drive: "Q:");
        var h = new SupervisorHarness(Config(alpha));
        await h.StartAsync();
        h.Rclone.ConfirmUnmountAfterCall("Q:", int.MaxValue);
        var alphaMoved = alpha with { Mount = alpha.Mount with { Drive = "R:" } };
        var beta = HostFixtures.Persistent("beta", drive: "Q:");
        await EditAsync(h, alphaMoved, beta);
        Assert.Equal(MountState.Draining, h.Snapshot("alpha").State);
        Assert.Equal(MountState.Ready, h.Snapshot("beta").State); // held for Q:

        await EditAsync(h, alphaMoved, HostFixtures.Persistent("beta", drive: "S:"));

        Assert.Equal(MountState.Mounted, h.Snapshot("beta").State);
        Assert.Contains(h.Rclone.MountCalls, c => c.MountPoint == "S:" && c.Fs.Contains("beta"));
        Assert.DoesNotContain(h.Rclone.MountCalls.Skip(1), c => c.MountPoint == "Q:");
    }

    // ------------------------------------------------------------------------------------------
    // One drain, one retry loop
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Protects:</b> a drain that is stuck retries on one timer. A suspend re-drives a host that is already
    /// draining; it must replace the retry timer it finds, not add a second one. <b>Catches:</b> two retry loops,
    /// seen as two unmount attempts per interval. A guard: in this order the
    /// suspend's budget disposes the earlier timer first, so this passes with <c>ArmDrainRetryTimer</c>'s own
    /// disposal removed. <c>WaitingToRetrySpecTests.A_drain_retry_that_has_already_fired_does_not_become_a_second_loop_behind_a_suspend</c>
    /// covers the order in which it does not.
    /// </summary>
    [Fact]
    public async Task A_suspend_that_re_drives_a_draining_host_leaves_one_retry_loop()
    {
        var h = new SupervisorHarness(Config(HostFixtures.Persistent("prod", drive: "P:")));
        await h.StartAsync();
        h.Rclone.ConfirmUnmountAfterCall("P:", int.MaxValue);
        await h.RunAsync(() => h.Supervisor.RepairAllAsync());
        Assert.Equal(MountState.Draining, h.Snapshot("prod").State);
        await h.RunAsync(() => h.Supervisor.SuspendAsync());
        Assert.Equal(MountState.Draining, h.Snapshot("prod").State);

        // Past the suspend's own first retry, so what is counted is the steady cadence: one attempt per interval.
        await h.AdvanceAsync(TimeSpan.FromSeconds(10));
        var before = h.Rclone.UnmountCallCountFor("P:");
        for (var i = 0; i < 4; i++)
        {
            await h.AdvanceAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(before + 4, h.Rclone.UnmountCallCountFor("P:"));
    }

    // ------------------------------------------------------------------------------------------
    // Reconciliation and a mount that serves another host (ADR-017)
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Protects:</b> ADR-017's "reconciliation catches a mount pointing at the wrong host". The host believes it
    /// is Mounted at P:, but P: now serves another remote. It is drained and remounts its own remote behind a
    /// fresh probe (I1). <b>Catches:</b> a reconciliation that compares drive letters only.
    /// </summary>
    [Fact]
    public async Task Reconciliation_drains_a_host_whose_letter_serves_another_remote_and_remounts_its_own()
    {
        var h = new SupervisorHarness(Config(HostFixtures.Persistent("prod", drive: "P:")));
        await h.StartAsync();
        Assert.Equal(MountState.Mounted, h.Snapshot("prod").State);
        var mountsBefore = h.Rclone.MountCalls.Count;
        h.Rclone.SimulateMountLost("P:");
        h.Rclone.SeedExistingMount("P:", "bosun-someone-else:/srv/share");

        await h.AdvanceAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(1, h.Rclone.UnmountCallCountFor("P:"));
        Assert.Equal(mountsBefore + 1, h.Rclone.MountCalls.Count);
        Assert.Equal(MountState.Mounted, h.Snapshot("prod").State);
        Assert.Equal(RcloneRemoteNaming.MountFsFor(HostFixtures.Persistent("prod", drive: "P:")), h.Rclone.MountCalls[^1].Fs);
        Assert.Equal([DrainCause.Automatic], h.Supervisor.GetTransitionHistory()
            .Where(t => t.HostKey == "prod" && t.To == MountState.Draining).Select(t => t.DrainCause!.Value));
    }

    /// <summary>
    /// <b>Protects:</b> the check does not touch a mount that serves the host's own remote.
    /// <b>Catches:</b> a comparison that is too strict (a drain on every tick).
    /// </summary>
    [Fact]
    public async Task Reconciliation_leaves_a_host_alone_whose_letter_serves_its_own_remote()
    {
        var h = new SupervisorHarness(Config(HostFixtures.Persistent("prod", drive: "P:")));
        await h.StartAsync();

        await h.AdvanceAsync(TimeSpan.FromSeconds(60));
        await h.AdvanceAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(0, h.Rclone.UnmountCallCountFor("P:"));
        Assert.Single(h.Rclone.MountCalls);
    }
    /// <summary>
    /// <b>Protects:</b> a healthy mount that rclone lists under its canonical name (a <c>{hash}</c> suffix, when an
    /// <c>RCLONE_SFTP_*</c> variable is set) is left alone. <b>Catches:</b> plain string equality, which would drain and
    /// remount every drive on every tick.
    /// </summary>
    [Fact]
    public async Task Reconciliation_leaves_a_host_alone_when_rclone_adds_its_own_suffix_to_the_remote_name()
    {
        var h = new SupervisorHarness(Config(HostFixtures.Persistent("prod", drive: "P:")));
        await h.StartAsync();
        var fs = h.Rclone.MountCalls[^1].Fs;
        h.Rclone.SimulateMountLost("P:");
        h.Rclone.SeedExistingMount("P:", fs.Replace(":", "{aB-_1}:"));

        await h.AdvanceAsync(TimeSpan.FromSeconds(60));
        await h.AdvanceAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(0, h.Rclone.UnmountCallCountFor("P:"));
        Assert.Single(h.Rclone.MountCalls);
        Assert.Equal(MountState.Mounted, h.Snapshot("prod").State);
    }
}
