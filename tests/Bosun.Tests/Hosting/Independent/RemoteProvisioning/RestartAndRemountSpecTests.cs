using Bosun.Configuration;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Independent.SuspendBudget;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Hosting.Independent.RemoteProvisioning;

/// <summary>
/// bs-dh6n (ADR-012 amendment 2, decisions 6 and 8): the drain step taken at once when rclone is restarted, and
/// the remount record put back when an attempt is abandoned for an unconfirmed remote. Both repeat something
/// without waiting for a timer, so both are checked for repeating it too often.
/// </summary>
public sealed class RestartAndRemountSpecTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private static readonly HostConfig Alpha = HostFixtures.Persistent("alpha", drive: "P:");
    private static readonly HostConfig Archive = HostFixtures.OnDemand("archive", drive: "Q:");

    [Fact]
    public async Task However_often_rclone_restarts_a_stuck_drain_keeps_one_retry_every_five_seconds()
    {
        var h = new SuspendBudgetHarness(Config(Alpha));
        await h.StartAsync();
        h.Rclone.ConfirmUnmountAtCall("P:", int.MaxValue);
        await h.RunAsync(() => h.Supervisor.RequestUnmountAsync("alpha"));
        await h.AdvanceSecondsAsync(12);

        for (var i = 0; i < 10; i++)
        {
            var before = h.Rclone.UnmountCount("P:");
            await h.RunAsync(() => h.Supervisor.OnRcloneRestartedAsync());
            Assert.Equal(before + 1, h.Rclone.UnmountCount("P:"));
        }

        // A retry timer left running by each restart would make this ten times as many.
        var settled = h.Rclone.UnmountCount("P:");
        await h.AdvanceSecondsAsync(60);
        Assert.InRange(h.Rclone.UnmountCount("P:") - settled, 11, 13);
        Assert.Equal(MountState.Draining, h.State("alpha"));
    }

    [Fact]
    public async Task A_restart_never_unmounts_the_drive_that_took_over_the_letter()
    {
        // archive is given P: while alpha is still being unmounted from it. The restart completes alpha's drain,
        // which lets archive have the letter; nothing left of alpha's drain may then take archive's drive down.
        var h = new SuspendBudgetHarness(Config(Alpha));
        await h.StartAsync();
        h.Rclone.ConfirmUnmountAtCall("P:", int.MaxValue);
        await h.ReloadAsync(Config(Alpha with { Mount = Alpha.Mount with { Drive = "R:" } }, HostFixtures.Persistent("archive", drive: "P:")));
        Assert.Equal(MountState.Ready, h.State("archive"));

        h.Rclone.ConfirmUnmountAtCall("P:", 1);
        await h.RunAsync(() => h.Supervisor.OnRcloneRestartedAsync());
        await h.RunAsync(() => h.Supervisor.OnRcloneRestartedAsync());
        var unmounts = h.Rclone.UnmountCount("P:");
        await h.AdvanceSecondsAsync(60);

        Assert.Equal(unmounts, h.Rclone.UnmountCount("P:"));
        Assert.Equal("bosun-archive:/srv/share", h.Rclone.FsAt("P:"));
        Assert.Equal("bosun-alpha:/srv/share", h.Rclone.FsAt("R:"));
        Assert.Equal(1, h.Rclone.MountCount("P:") - 1);
    }

    [Fact]
    public async Task A_restart_while_the_machine_sleeps_finishes_the_unmount_and_mounts_nothing()
    {
        // I8. The drain ends inside the suspend, at the moment a restart is announced.
        var h = new SuspendBudgetHarness(Config(Alpha));
        await h.StartAsync();
        h.Rclone.ConfirmUnmountAtCall("P:", int.MaxValue);
        await h.SuspendAsync();
        h.Rclone.ConfirmUnmountAtCall("P:", 1);

        await h.RunAsync(() => h.Supervisor.OnRcloneRestartedAsync());
        await h.AdvanceSecondsAsync(60);

        Assert.Null(h.Rclone.FsAt("P:"));
        Assert.Equal(1, h.Rclone.MountCount("P:"));
        await h.ResumeAsync();
        Assert.Equal(MountState.Mounted, h.State("alpha"));
    }

    [Fact]
    public async Task An_abandoned_remount_is_not_tried_again_until_the_remote_is_confirmed_and_then_once_each_time()
    {
        // The worst case for the record that is put back: the remote is confirmed when the attempt begins and in
        // doubt when it would mount, again and again. Each confirmation may cost one attempt, and time costs none.
        var (h, ledger) = await SleptWithArchiveMountedAsync();
        var definition = RemoteDefinition.Of(Archive);
        h.Gate.HoldNextDeep("archive");
        var resume = h.Supervisor.ResumeAsync();
        var probes = h.Probe.DeepCount("archive");
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            await AbandonAsync(h, ledger);
            Assert.NotEqual(MountState.Mounted, h.State("archive"));
            await h.AdvanceAsync(TimeSpan.FromSeconds(61)).WaitAsync(Guard);
            Assert.Equal(probes, h.Probe.DeepCount("archive"));
            Assert.Equal(1, h.Rclone.MountCount("Q:"));

            h.Gate.HoldNextDeep("archive");
            ledger.MarkProvisioned("archive", definition);
        }

        await PumpUntilAsync(h, () => h.Gate.IsHolding);
        h.Gate.Release(Bosun.Probe.DeepProbeOutcome.Success);
        await PumpUntilAsync(h, () => h.State("archive") == MountState.Mounted);
        await resume;
        Assert.Equal(2, h.Rclone.MountCount("Q:"));
    }

    [Fact]
    public async Task A_remount_that_was_put_back_is_dropped_when_the_user_says_unmount()
    {
        // The record is on its way back into the queue, the drive is not up, and the user clicks Unmount: the
        // remote being confirmed afterwards may not mount the drive behind their back (ADR-022 decision 5).
        var (h, ledger) = await SleptWithArchiveMountedAsync();
        h.Gate.HoldNextDeep("archive");
        var resume = h.Supervisor.ResumeAsync();
        await AbandonAsync(h, ledger);
        await resume;

        await h.RunAsync(() => h.Supervisor.RequestUnmountAsync("archive"));
        ledger.MarkProvisioned("archive", RemoteDefinition.Of(Archive));
        await h.AdvanceSecondsAsync(30);

        Assert.Equal(1, h.Rclone.MountCount("Q:"));
        Assert.NotEqual(MountState.Mounted, h.State("archive"));
    }

    [Fact]
    public async Task A_persistent_mount_abandoned_for_its_remote_rests_until_the_remote_is_confirmed()
    {
        var ledger = new RemoteLedger();
        ledger.MarkProvisioned("alpha", RemoteDefinition.Of(Alpha));
        var h = new SuspendBudgetHarness(Config(Alpha));
        h.Supervisor.AttachRemoteLedger(ledger);
        h.Gate.HoldNextDeep("alpha");
        var start = h.Supervisor.StartAsync();
        await AbandonAsync(h, ledger, "alpha");
        await start;

        var probes = h.Probe.DeepCount("alpha");
        await h.AdvanceAsync(TimeSpan.FromMinutes(20)).WaitAsync(Guard);
        Assert.Equal(probes, h.Probe.DeepCount("alpha"));
        Assert.Equal(0, h.Rclone.MountCount("P:"));

        ledger.MarkProvisioned("alpha", RemoteDefinition.Of(Alpha));
        await PumpUntilAsync(h, () => h.State("alpha") == MountState.Mounted);
        Assert.Equal(1, h.Rclone.MountCount("P:"));
    }

    private static async Task<(SuspendBudgetHarness, RemoteLedger)> SleptWithArchiveMountedAsync()
    {
        var ledger = new RemoteLedger();
        ledger.MarkProvisioned("archive", RemoteDefinition.Of(Archive));
        var h = new SuspendBudgetHarness(Config(Archive));
        h.Supervisor.AttachRemoteLedger(ledger);
        await h.StartAsync();
        await h.RunAsync(() => h.Supervisor.RequestMountAsync("archive"));
        await h.SuspendAsync();
        Assert.Equal(1, h.Rclone.MountCount("Q:"));
        return (h, ledger);
    }

    /// <summary>The deep probe that is held passes, and the remote stopped being confirmed while it ran.</summary>
    private static async Task AbandonAsync(SuspendBudgetHarness h, RemoteLedger ledger, string key = "archive")
    {
        await PumpUntilAsync(h, () => h.Gate.IsHolding);
        ledger.MarkUnknown(key);
        h.Gate.Release(Bosun.Probe.DeepProbeOutcome.Success);
        await PumpUntilAsync(h, () => h.State(key) == MountState.Ready);
    }

    /// <summary>A released probe resumes the supervisor on another thread, so pumping once is not enough.</summary>
    private static async Task PumpUntilAsync(SuspendBudgetHarness h, Func<bool> done)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(watch.Elapsed < Guard, "never happened");
            _ = h.Supervisor.DrainAsync();
            await Task.Run(static () => { });
        }
    }

    private static BosunConfig Config(params HostConfig[] hosts) => HostFixtures.Build(HostFixtures.Global(), hosts);
}
