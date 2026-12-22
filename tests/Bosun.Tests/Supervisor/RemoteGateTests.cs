using Bosun.Probe;
using Bosun.Configuration;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Independent.SuspendBudget;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor;

/// <summary>
/// bs-dh6n: nothing mounts through an rclone remote that is not known to match the definition the
/// supervisor holds for the host. A host whose hostname changed from A to B, whose remote could not be
/// rewritten, would otherwise probe B, deep-probe through <c>bosun-&lt;key&gt;</c> (still A) and mount A's
/// files under B's name. Fakes and a fake clock only.
/// </summary>
public sealed class RemoteGateTests
{
    private static RemoteDefinition Def(HostConfig host) => RemoteDefinition.Of(host);

    private static SupervisorHarness Harness(RemoteLedger ledger, params HostConfig[] hosts)
    {
        var harness = new SupervisorHarness(HostFixtures.Build(HostFixtures.Global(), hosts));
        harness.Supervisor.AttachRemoteLedger(ledger);
        return harness;
    }

    [Fact]
    public async Task A_supervisor_nobody_gave_a_ledger_does_not_check_remotes()
    {
        var host = HostFixtures.Persistent("nas");
        var harness = new SupervisorHarness(HostFixtures.Build(HostFixtures.Global(), host));

        await harness.StartAsync();

        Assert.Equal(MountState.Mounted, harness.Snapshot("nas").State);
    }

    [Fact]
    public async Task A_persistent_host_whose_remote_is_not_confirmed_is_neither_deep_probed_nor_mounted()
    {
        var host = HostFixtures.Persistent("nas");
        var harness = Harness(new RemoteLedger(), host);

        await harness.StartAsync();

        Assert.Equal(MountState.Ready, harness.Snapshot("nas").State);
        Assert.Empty(harness.Rclone.MountCalls);
        Assert.Empty(harness.Probe.PreMountProbeCalls);
    }

    [Fact]
    public async Task An_unconfirmed_remote_while_rcd_is_down_means_no_deep_probe_no_mount_and_no_repeat()
    {
        // After an rcd restart the ledger is cleared (rclone.conf may hold an address Bosun has since replaced),
        // and rclone's own status can lag a process that already answers, so nothing here depends on it: with the
        // remote unconfirmed there is not even a deep probe, and the host rests in Ready. (An earlier version
        // skipped the check before the probe while rcd was reported down; the check after the probe then
        // refused, the drain re-enabled the host, and it went round again with nothing to stop it.)
        var host = HostFixtures.Persistent("nas");
        var ledger = new RemoteLedger();
        ledger.Clear();
        var harness = Harness(ledger, host);

        await harness.StartAsync();
        await harness.AdvanceAsync(TimeSpan.FromMinutes(30));

        Assert.Empty(harness.Probe.PreMountProbeCalls);
        Assert.Empty(harness.Rclone.MountCalls);
        Assert.Equal(MountState.Ready, harness.Snapshot("nas").State);
    }

    [Fact]
    public async Task The_host_is_mounted_when_its_remote_is_confirmed_and_the_others_were_never_held_back()
    {
        var nas = HostFixtures.Persistent("nas");
        var media = HostFixtures.Persistent("media", drive: "Q:");
        var ledger = new RemoteLedger();
        ledger.MarkProvisioned("media", Def(media));
        ledger.MarkFailed("nas", Def(nas), "config/create refused");
        var harness = Harness(ledger, nas, media);

        await harness.StartAsync();

        Assert.Equal(MountState.Mounted, harness.Snapshot("media").State);
        Assert.Equal(MountState.Ready, harness.Snapshot("nas").State);
        Assert.Single(harness.Rclone.MountCalls);

        // Provisioning succeeds on a retry: no user action, the host mounts.
        await harness.RunAsync(() =>
        {
            ledger.MarkProvisioned("nas", Def(nas));
            return Task.CompletedTask;
        });

        Assert.Equal(MountState.Mounted, harness.Snapshot("nas").State);
        Assert.Equal(2, harness.Rclone.MountCalls.Count);
    }

    [Fact]
    public async Task A_manual_mount_of_an_on_demand_host_is_refused_aloud_with_the_reason_then_works_once_confirmed()
    {
        var host = HostFixtures.OnDemand("archive");
        var ledger = new RemoteLedger();
        ledger.MarkFailed("archive", Def(host), "config/create refused");
        var harness = Harness(ledger, host);
        await harness.StartAsync();

        var refused = await Assert.ThrowsAsync<MountRequestRefusedException>(
            () => harness.RunAsync(() => harness.Supervisor.RequestMountAsync("archive")));

        Assert.Equal("archive", refused.HostKey);
        Assert.Contains("config/create refused", refused.Message, StringComparison.Ordinal);
        Assert.Empty(harness.Rclone.MountCalls);
        Assert.Equal(MountState.Ready, harness.Snapshot("archive").State);

        ledger.MarkProvisioned("archive", Def(host));
        await harness.RunAsync(() => harness.Supervisor.RequestMountAsync("archive"));

        Assert.Equal(MountState.Mounted, harness.Snapshot("archive").State);
    }

    [Fact]
    public async Task A_remote_that_stops_being_confirmed_during_the_deep_probe_is_not_mounted()
    {
        var host = HostFixtures.Persistent("nas");
        var ledger = new RemoteLedger();
        ledger.MarkProvisioned("nas", Def(host));
        var harness = Harness(ledger, host);

        // The deep probe passes, but while it was in flight a rewrite of the remote began.
        harness.Probe.OnPreMountProbe = _ => ledger.MarkUnknown("nas");
        await harness.StartAsync();

        // Exactly one probe, however long it is left: the abandoned attempt does not go round again by itself,
        // because the check before the probe reads the same ledger and now refuses.
        await harness.AdvanceAsync(TimeSpan.FromMinutes(30));
        Assert.Single(harness.Probe.PreMountProbeCalls);
        Assert.Empty(harness.Rclone.MountCalls);
        Assert.Equal(MountState.Ready, harness.Snapshot("nas").State);

        // Not a mount failure: nothing counted against the host, and it mounts when the remote is confirmed.
        harness.Probe.OnPreMountProbe = null;
        await harness.RunAsync(() =>
        {
            ledger.MarkProvisioned("nas", Def(host));
            return Task.CompletedTask;
        });

        Assert.Equal(MountState.Mounted, harness.Snapshot("nas").State);
        Assert.Single(harness.Rclone.MountCalls);
        Assert.Equal(2, harness.Probe.PreMountProbeCalls.Count);
    }

    [Fact]
    public async Task Moving_a_host_to_another_machine_drains_it_and_mounts_again_only_after_the_new_definition_is_confirmed()
    {
        var before = HostFixtures.Persistent("nas") with { Hostname = "nas.a.example.com" };
        var ledger = new RemoteLedger();
        ledger.MarkProvisioned("nas", Def(before));
        var harness = Harness(ledger, before);
        await harness.StartAsync();
        Assert.Equal(MountState.Mounted, harness.Snapshot("nas").State);

        // The edit lands, the remote is being rewritten and the rewrite fails.
        var after = before with { Hostname = "nas.b.example.com" };
        ledger.MarkFailed("nas", Def(after), "config/create refused");
        await harness.RunAsync(() => harness.Supervisor.ConfigChangedAsync(HostFixtures.Build(HostFixtures.Global(), after)));
        await harness.AdvanceAsync(TimeSpan.FromMinutes(10));

        Assert.Single(harness.Rclone.UnmountCalls);
        Assert.Single(harness.Rclone.MountCalls);
        Assert.NotEqual(MountState.Mounted, harness.Snapshot("nas").State);
        Assert.Contains("nas.b.example.com", harness.Probe.ShallowProbeCalls);

        await harness.RunAsync(() =>
        {
            ledger.MarkProvisioned("nas", Def(after));
            return Task.CompletedTask;
        });
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));

        Assert.Equal(MountState.Mounted, harness.Snapshot("nas").State);
        Assert.Equal(2, harness.Rclone.MountCalls.Count);
    }

    [Fact]
    public async Task A_remote_confirmed_before_the_supervisor_hears_of_the_edit_still_mounts_once_it_does()
    {
        var before = HostFixtures.Persistent("nas") with { Hostname = "nas.a.example.com" };
        var after = before with { Hostname = "nas.b.example.com" };
        var ledger = new RemoteLedger();
        ledger.MarkProvisioned("nas", Def(before));
        var harness = Harness(ledger, before);
        await harness.StartAsync();

        // Provisioning is quicker than the supervisor's channel: the ledger already holds the new definition.
        ledger.MarkProvisioned("nas", Def(after));
        await harness.RunAsync(() => harness.Supervisor.ConfigChangedAsync(HostFixtures.Build(HostFixtures.Global(), after)));
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));

        Assert.Equal(MountState.Mounted, harness.Snapshot("nas").State);
        Assert.Equal(2, harness.Rclone.MountCalls.Count);
    }

    [Fact]
    public async Task A_mounted_host_whose_definition_is_unchanged_is_not_drained_because_reprovisioning_failed()
    {
        var host = HostFixtures.Persistent("nas");
        var ledger = new RemoteLedger();
        ledger.MarkProvisioned("nas", Def(host));
        var harness = Harness(ledger, host);
        await harness.StartAsync();

        ledger.MarkFailed("nas", Def(host), "rcd restarted during the call");
        await harness.AdvanceAsync(TimeSpan.FromHours(1));

        Assert.Equal(MountState.Mounted, harness.Snapshot("nas").State);
        Assert.Empty(harness.Rclone.UnmountCalls);
    }

    [Fact]
    public async Task A_cosmetic_edit_to_a_mounted_host_does_not_touch_it_whatever_the_ledger_says()
    {
        var host = HostFixtures.Persistent("nas");
        var ledger = new RemoteLedger();
        ledger.MarkProvisioned("nas", Def(host));
        var harness = Harness(ledger, host);
        await harness.StartAsync();

        ledger.MarkFailed("nas", Def(host), "rcd restarted during the call");
        var renamed = host with { DisplayName = "Renamed" };
        await harness.RunAsync(() => harness.Supervisor.ConfigChangedAsync(HostFixtures.Build(HostFixtures.Global(), renamed)));

        Assert.Equal(MountState.Mounted, harness.Snapshot("nas").State);
        Assert.Empty(harness.Rclone.UnmountCalls);
    }

    [Fact]
    public async Task A_remount_after_resume_waits_for_the_remote_and_is_not_lost()
    {
        var host = HostFixtures.OnDemand("archive", drive: "Q:");
        var ledger = new RemoteLedger();
        ledger.MarkProvisioned("archive", Def(host));
        var h = new SuspendBudgetHarness(HostFixtures.Build(HostFixtures.Global(suspendUnmountTimeoutSeconds: 3), host));
        h.Supervisor.AttachRemoteLedger(ledger);
        await h.StartAsync();
        await h.RunAsync(() => h.Supervisor.RequestMountAsync("archive"));
        Assert.Equal(MountState.Mounted, h.State("archive"));

        await h.SuspendAsync();

        // The machine slept; rcd came back, and what its remotes hold has not been confirmed again at resume.
        ledger.Clear();
        await h.ResumeAsync();

        Assert.Equal(MountState.Ready, h.State("archive"));
        Assert.Equal(1, h.Rclone.MountCount("Q:"));

        await h.RunAsync(() =>
        {
            ledger.MarkProvisioned("archive", Def(host));
            return Task.CompletedTask;
        });

        Assert.Equal(MountState.Mounted, h.State("archive"));
        Assert.Equal(2, h.Rclone.MountCount("Q:"));
    }

    // ---- ADR-022 remount record and the abandoned attempt (bs-dh6n, ADR-012 amendment) ----

    /// <summary>An on-demand host that was mounted when the machine slept, resumed with its remote confirmed except
    /// that, while the remount's deep probe is in flight, the remote stops being confirmed.</summary>
    private static async Task<(SupervisorHarness Harness, RemoteLedger Ledger, HostConfig Host)> AbandonedRemountAsync()
    {
        var host = HostFixtures.OnDemand("archive", drive: "Q:");
        var ledger = new RemoteLedger();
        ledger.MarkProvisioned("archive", Def(host));
        var harness = Harness(ledger, host);
        await harness.StartAsync();
        await harness.RunAsync(() => harness.Supervisor.RequestMountAsync("archive"));
        Assert.Equal(MountState.Mounted, harness.Snapshot("archive").State);

        await harness.RunAsync(() => harness.Supervisor.SuspendAsync());
        harness.Probe.OnPreMountProbe = _ =>
        {
            harness.Probe.OnPreMountProbe = null;
            ledger.MarkUnknown("archive");
        };
        await harness.RunAsync(() => harness.Supervisor.ResumeAsync());

        // The attempt was abandoned (one deep probe, no second mount/mount) and the host rests in Ready.
        Assert.Single(harness.Probe.PreMountProbeCalls.Skip(1));
        Assert.Single(harness.Rclone.MountCalls);
        Assert.Equal(MountState.Ready, harness.Snapshot("archive").State);
        return (harness, ledger, host);
    }

    [Fact]
    public async Task A_remount_abandoned_because_the_remote_was_not_confirmed_is_not_spent_and_mounts_when_it_is()
    {
        var (harness, ledger, host) = await AbandonedRemountAsync();

        // Well inside the ten minutes the record may wait after the resume.
        await harness.AdvanceAsync(TimeSpan.FromMinutes(4));
        await harness.RunAsync(() =>
        {
            ledger.MarkProvisioned("archive", Def(host));
            return Task.CompletedTask;
        });

        Assert.Equal(MountState.Mounted, harness.Snapshot("archive").State);
        Assert.Equal(2, harness.Rclone.MountCalls.Count);
    }

    [Fact]
    public async Task A_remount_record_put_back_by_an_abandoned_attempt_keeps_its_original_deadline()
    {
        var (harness, ledger, host) = await AbandonedRemountAsync();

        // The deadline is ten minutes after the resume, not after the abandoned attempt, so a remote confirmed
        // after it finds no record: the drive is not mounted behind the user's back.
        await harness.AdvanceAsync(TimeSpan.FromMinutes(11));
        await harness.RunAsync(() =>
        {
            ledger.MarkProvisioned("archive", Def(host));
            return Task.CompletedTask;
        });

        Assert.Equal(MountState.Ready, harness.Snapshot("archive").State);
        Assert.Single(harness.Rclone.MountCalls);
    }

    [Fact]
    public async Task A_remount_whose_deep_probe_really_fails_still_spends_the_record()
    {
        var host = HostFixtures.OnDemand("archive", drive: "Q:");
        var ledger = new RemoteLedger();
        ledger.MarkProvisioned("archive", Def(host));
        var harness = Harness(ledger, host);
        await harness.StartAsync();
        await harness.RunAsync(() => harness.Supervisor.RequestMountAsync("archive"));
        await harness.RunAsync(() => harness.Supervisor.SuspendAsync());

        harness.Probe.EnqueueDeep("archive", DeepProbeOutcome.Timeout);
        await harness.RunAsync(() => harness.Supervisor.ResumeAsync());

        // Whatever happens next, nothing remounts it unasked: the record went with the failed attempt.
        await harness.AdvanceAsync(TimeSpan.FromMinutes(8));
        Assert.Single(harness.Rclone.MountCalls);
        Assert.NotEqual(MountState.Mounted, harness.Snapshot("archive").State);
    }

    // ---- a host removed and put back while its drive is still coming down (bs-dh6n) ----

    [Fact]
    public async Task A_host_removed_and_put_back_while_its_drive_is_coming_down_is_supervised_again_when_the_drain_ends()
    {
        var alpha = HostFixtures.Persistent("alpha", drive: "P:");
        var beta = HostFixtures.Persistent("beta", drive: "Q:");
        var both = HostFixtures.Build(HostFixtures.Global(), alpha, beta);
        var h = new SuspendBudgetHarness(both);
        await h.StartAsync();
        Assert.Equal(MountState.Mounted, h.State("alpha"));

        // The drive is slow to go: the unmount is not confirmed by the first two calls.
        h.Rclone.ConfirmUnmountAtCall("P:", 3);
        await h.ReloadAsync(HostFixtures.Build(HostFixtures.Global(), beta));
        Assert.Equal(MountState.Draining, h.State("alpha"));
        await h.ReloadAsync(both);

        await h.AdvanceAsync(TimeSpan.FromMinutes(2));

        Assert.True(h.IsSupervised("alpha"));
        Assert.Equal(MountState.Mounted, h.State("alpha"));
        Assert.Equal(2, h.Rclone.MountCount("P:"));
    }

    [Fact]
    public async Task A_host_removed_while_its_drive_comes_down_and_not_put_back_is_still_evicted()
    {
        var alpha = HostFixtures.Persistent("alpha", drive: "P:");
        var beta = HostFixtures.Persistent("beta", drive: "Q:");
        var h = new SuspendBudgetHarness(HostFixtures.Build(HostFixtures.Global(), alpha, beta));
        await h.StartAsync();

        h.Rclone.ConfirmUnmountAtCall("P:", 3);
        await h.ReloadAsync(HostFixtures.Build(HostFixtures.Global(), beta));
        await h.AdvanceAsync(TimeSpan.FromMinutes(2));

        Assert.False(h.IsSupervised("alpha"));
        Assert.Equal(1, h.Rclone.MountCount("P:"));
    }

    // ---- GetSnapshot from another thread (bs-dh6n) ----

    [Fact]
    public async Task A_snapshot_taken_while_hosts_are_added_and_removed_never_throws()
    {
        var alpha = HostFixtures.Persistent("alpha", drive: "P:");
        var h = new SuspendBudgetHarness(HostFixtures.Build(HostFixtures.Global(), alpha));
        await h.StartAsync();

        using var stop = new CancellationTokenSource();
        var failure = default(Exception);
        var reader = Task.Run(() =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    _ = h.Supervisor.GetSnapshot();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        for (var i = 0; i < 40; i++)
        {
            var extra = HostFixtures.OnDemand($"extra{i}", drive: "S:");
            await h.ReloadAsync(HostFixtures.Build(HostFixtures.Global(), alpha, extra));
            await h.ReloadAsync(HostFixtures.Build(HostFixtures.Global(), alpha));
        }

        await stop.CancelAsync();
        await reader;
        Assert.Null(failure);
    }

    [Fact]
    public async Task A_drain_waiting_out_its_retry_is_taken_when_rclone_is_restarted_not_five_seconds_later()
    {
        // The unmount found rcd gone and was not confirmed; the replacement holds nothing the old one did, so the
        // step is repeated at once, once, for this restart. No clock is advanced.
        var alpha = HostFixtures.Persistent("alpha", drive: "P:");
        var beta = HostFixtures.Persistent("beta", drive: "Q:");
        var h = new SuspendBudgetHarness(HostFixtures.Build(HostFixtures.Global(), alpha, beta));
        await h.StartAsync();

        h.Rclone.ConfirmUnmountAtCall("P:", 2);
        await h.ReloadAsync(HostFixtures.Build(HostFixtures.Global(), beta));
        Assert.Equal(MountState.Draining, h.State("alpha"));
        Assert.Equal(1, h.Rclone.UnmountCount("P:"));

        await h.RunAsync(() => h.Supervisor.OnRcloneRestartedAsync());

        Assert.Equal(2, h.Rclone.UnmountCount("P:"));
        Assert.False(h.IsSupervised("alpha"));
    }
}
