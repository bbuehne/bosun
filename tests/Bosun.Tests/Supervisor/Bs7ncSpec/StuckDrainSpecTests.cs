using Bosun.Health;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;
using Microsoft.Extensions.Logging;

namespace Bosun.Tests.Supervisor.Bs7ncSpec;

/// <summary>
/// bs-7nc, decision 1 (ARCHITECTURE §4 rule 4 as amended; ADR-020 amendment of 2026-12-04): a drain whose
/// forced unmount is still not confirmed by <c>mount/listmounts</c> 2 minutes after the escalation gets ONE
/// rclone restart through the Repair menu's restarter, fired off the channel; at most one per episode; one
/// serves every drain under way; none within 10 minutes of the last; none while suspended, and sleep is not
/// stuck time; the <c>mount.drain-stuck</c> issue (Degraded) names the drive(s) and clears only when the
/// drains confirm; <c>Draining -&gt; Disabled</c> only on a listmounts confirmation.
/// </summary>
/// <remarks>Written from the spec by the test author, independently of the implementer's tests.</remarks>
public sealed class StuckDrainSpecTests
{
    private static readonly TimeSpan Two = TimeSpan.FromMinutes(2);

    /// <summary>One drain retry interval ("5-second retries") plus a second of step granularity: the
    /// stuck check can only happen at a drain step, so a request is due at most this long after the mark.</summary>
    private static readonly TimeSpan RetrySlack = TimeSpan.FromSeconds(6);

    private static Bs7ncRig Rig(params Bosun.Configuration.HostConfig[] hosts) =>
        new(HostFixtures.Build(HostFixtures.Global(), hosts));

    /// <summary>Starts a stuck user-unmount drain of a mounted persistent host and steps until it has
    /// escalated (the step in which the forced unmount is sent: two unmount calls in one step). Returns the
    /// escalation time.</summary>
    private static async Task<DateTimeOffset> BeginStuckDrainAndEscalateAsync(Bs7ncRig rig, string key, string drive)
    {
        rig.StickUnmount(drive);
        await rig.RunAsync(() => rig.Supervisor.RequestUnmountAsync(key));
        Assert.Equal(MountState.Draining, rig.Snapshot(key).State);
        return await WaitForEscalationAsync(rig, drive);
    }

    private static async Task<DateTimeOffset> WaitForEscalationAsync(Bs7ncRig rig, string drive)
    {
        for (var i = 0; i < 60; i++)
        {
            var before = rig.Rclone.UnmountCallCountFor(drive);
            await rig.StepAsync(TimeSpan.FromSeconds(1));
            if (rig.Rclone.UnmountCallCountFor(drive) - before >= 2)
            {
                return rig.Now;
            }
        }

        throw new Xunit.Sdk.XunitException($"The drain at {drive} never escalated to a forced unmount within 60 s");
    }

    private static async Task StepToAsync(Bs7ncRig rig, DateTimeOffset target)
    {
        if (target > rig.Now)
        {
            await rig.StepAsync(target - rig.Now);
        }
    }

    // ------------------------------------------------------------------------------------------
    // Timing: counted from the escalation, not from the drain start
    // ------------------------------------------------------------------------------------------

    /// <summary>Bug caught: the 2 minutes counted from the start of the drain (or no wait at all), or the
    /// restart never requested; the restart "completing" the drain.</summary>
    [Fact]
    public async Task No_restart_until_two_minutes_after_the_escalation_then_exactly_one()
    {
        var rig = Rig(HostFixtures.Persistent("alpha", drive: "P:"));
        await rig.StartAsync();
        var escalated = await BeginStuckDrainAndEscalateAsync(rig, "alpha", "P:");

        await StepToAsync(rig, escalated + Two - TimeSpan.FromSeconds(1));
        Assert.Equal(0, rig.RestartRequests);
        Assert.Null(rig.StuckIssue);

        await StepToAsync(rig, escalated + Two + RetrySlack);
        Assert.Equal(1, rig.RestartRequests);
        await rig.WaitForRestartCallsAsync(1);

        // Asking for the restart is not a confirmation: the host is still Draining, and never was Disabled.
        Assert.Equal(MountState.Draining, rig.Snapshot("alpha").State);
        Assert.False(rig.HadTransition("alpha", MountState.Draining, MountState.Disabled));

        var issue = rig.StuckIssue;
        Assert.NotNull(issue);
        Assert.Equal(HealthLevel.Degraded, issue.Severity);
        Assert.Contains("P:", issue.Detail);
    }

    /// <summary>Bug caught: a stuck check at a drain step that runs before the step's own unmount and
    /// listmounts, so a drain that confirms on the very step that reaches the mark still buys a restart
    /// and an issue for a drive that is already gone.</summary>
    [Fact]
    public async Task A_drain_that_confirms_on_the_step_that_reaches_the_mark_gets_no_restart_and_no_issue()
    {
        var rig = Rig(HostFixtures.Persistent("alpha", drive: "P:"));
        await rig.StartAsync();
        var escalated = await BeginStuckDrainAndEscalateAsync(rig, "alpha", "P:");

        await StepToAsync(rig, escalated + Two - TimeSpan.FromSeconds(1));
        Assert.Equal(0, rig.RestartRequests);

        // The drive goes away on the next unmount call, whichever step that is (the one at or after the mark).
        rig.UnstickUnmountOnNextCall("P:");
        await rig.StepAsync(RetrySlack);

        Assert.True(rig.HadTransition("alpha", MountState.Draining, MountState.Disabled));
        Assert.Equal(0, rig.RestartRequests);
        Assert.Null(rig.StuckIssue);
    }

    // ------------------------------------------------------------------------------------------
    // Only listmounts completes the drain; one restart per episode
    // ------------------------------------------------------------------------------------------

    /// <summary>Bug caught: a completed restart treated as a confirmed unmount (the I2/rule 4 lie the
    /// state machine must never tell); a second automatic restart for the same episode; retries stopping
    /// after the restart; the issue cleared by the restart rather than by the confirmation.</summary>
    [Fact]
    public async Task A_restart_that_completes_with_the_drive_still_listed_changes_nothing_and_is_not_repeated()
    {
        var rig = Rig(HostFixtures.Persistent("alpha", drive: "P:"));
        await rig.StartAsync();
        var escalated = await BeginStuckDrainAndEscalateAsync(rig, "alpha", "P:");
        await StepToAsync(rig, escalated + Two + RetrySlack);
        await rig.WaitForRestartCallsAsync(1);

        // rcd reports healthy again, and the supervisor reconciles -- but the drive is still listed.
        await rig.RunAsync(() => rig.Supervisor.OnRcloneRestartedAsync());
        var unmountsAfterRestart = rig.Rclone.UnmountCallCountFor("P:");

        await rig.StepAsync(TimeSpan.FromMinutes(25));

        Assert.Equal(MountState.Draining, rig.Snapshot("alpha").State);
        Assert.False(rig.HadTransition("alpha", MountState.Draining, MountState.Disabled));
        Assert.Equal(1, rig.RestartRequests);
        Assert.Equal(1, rig.Restarter.Calls);

        // Still retrying on its 5-second cadence: 25 minutes is 300 retries; allow generous slack.
        Assert.True(rig.Rclone.UnmountCallCountFor("P:") - unmountsAfterRestart >= 200,
            $"only {rig.Rclone.UnmountCallCountFor("P:") - unmountsAfterRestart} unmount retries in 25 minutes");

        var issue = rig.StuckIssue;
        Assert.NotNull(issue);
        Assert.Contains("P:", issue.Detail);
    }

    /// <summary>Bug caught: the drain not noticing the drive is gone after the restart (waiting for some
    /// other signal), or the issue not clearing at the confirmation.</summary>
    [Fact]
    public async Task A_restart_that_drops_the_mount_lets_the_next_retry_confirm_the_drain_and_clears_the_issue()
    {
        var rig = Rig(HostFixtures.Persistent("alpha", drive: "P:"));
        await rig.StartAsync();
        var escalated = await BeginStuckDrainAndEscalateAsync(rig, "alpha", "P:");
        await StepToAsync(rig, escalated + Two + RetrySlack);
        await rig.WaitForRestartCallsAsync(1);
        Assert.NotNull(rig.StuckIssue);

        // The fresh rcd has no mounts.
        rig.Rclone.SimulateMountLost("P:");
        await rig.RunAsync(() => rig.Supervisor.OnRcloneRestartedAsync());
        await rig.StepAsync(RetrySlack);

        Assert.True(rig.HadTransition("alpha", MountState.Draining, MountState.Disabled));
        Assert.NotEqual(MountState.Draining, rig.Snapshot("alpha").State);
        Assert.Null(rig.StuckIssue);
        Assert.Equal(1, rig.RestartRequests);
        rig.AssertNothingReachedMountingExceptFromReady();
    }

    // ------------------------------------------------------------------------------------------
    // Several hosts
    // ------------------------------------------------------------------------------------------

    /// <summary>Bug caught: one restart per stuck host (two restarts, each dropping every mount); an issue
    /// that names only one drive; an issue cleared when the FIRST drain confirms; an issue that still names
    /// a drive whose drain has confirmed.</summary>
    [Fact]
    public async Task Two_hosts_stuck_at_once_cost_one_restart_and_the_issue_clears_only_when_both_confirm()
    {
        var rig = Rig(HostFixtures.Persistent("alpha", drive: "P:"), HostFixtures.Persistent("beta", drive: "Q:"));
        await rig.StartAsync();
        rig.StickUnmount("P:");
        rig.StickUnmount("Q:");
        await rig.RunAsync(() => rig.Supervisor.RequestUnmountAsync("alpha"));
        await rig.RunAsync(() => rig.Supervisor.RequestUnmountAsync("beta"));
        var escalated = await WaitForEscalationAsync(rig, "P:");

        await StepToAsync(rig, escalated + Two + TimeSpan.FromSeconds(30));
        Assert.Equal(1, rig.RestartRequests);
        await rig.WaitForRestartCallsAsync(1);

        var issue = rig.StuckIssue;
        Assert.NotNull(issue);
        Assert.Equal(HealthLevel.Degraded, issue.Severity);
        Assert.Contains("P:", issue.Detail);
        Assert.Contains("Q:", issue.Detail);

        // The restart dropped neither (still listed). Now P: goes; Q: stays stuck.
        rig.Rclone.SimulateMountLost("P:");
        await rig.StepAsync(RetrySlack);
        Assert.NotEqual(MountState.Draining, rig.Snapshot("alpha").State);
        Assert.Equal(MountState.Draining, rig.Snapshot("beta").State);

        issue = rig.StuckIssue;
        Assert.NotNull(issue);
        Assert.Contains("Q:", issue.Detail);
        Assert.DoesNotContain("P:", issue.Detail);

        // Long after: still one restart for this episode (both were under way when it was requested).
        await rig.StepAsync(TimeSpan.FromMinutes(15));
        Assert.Equal(1, rig.RestartRequests);

        rig.Rclone.SimulateMountLost("Q:");
        await rig.StepAsync(RetrySlack);
        Assert.NotEqual(MountState.Draining, rig.Snapshot("beta").State);
        Assert.Null(rig.StuckIssue);
    }

    /// <summary>Bug caught: no global limit (a fresh episode restarts rcd minutes after the last restart,
    /// dropping every mount in a loop); or the opposite, a drain held back by the limit never getting its
    /// restart once the limit lapses; or the held-back drain losing its issue.</summary>
    [Fact]
    public async Task A_new_episode_within_ten_minutes_waits_for_the_limit_to_lapse_and_keeps_its_issue_meanwhile()
    {
        var rig = Rig(HostFixtures.Persistent("alpha", drive: "P:"), HostFixtures.Persistent("beta", drive: "Q:"));
        await rig.StartAsync();

        // Episode 1: alpha, restarted, then its drive goes and the drain confirms.
        var escalatedAlpha = await BeginStuckDrainAndEscalateAsync(rig, "alpha", "P:");
        await rig.StepUntilAsync(() => rig.RestartRequests == 1, escalatedAlpha + Two + RetrySlack - rig.Now);
        Assert.Equal(1, rig.RestartRequests);
        var firstRestartAt = rig.Now;
        rig.Rclone.SimulateMountLost("P:");
        await rig.StepAsync(RetrySlack);
        Assert.NotEqual(MountState.Draining, rig.Snapshot("alpha").State);
        Assert.Null(rig.StuckIssue);

        // Episode 2 starts after the restart was requested, so that restart did not serve it.
        await BeginStuckDrainAndEscalateAsync(rig, "beta", "Q:");

        await StepToAsync(rig, firstRestartAt + TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        Assert.Equal(1, rig.RestartRequests);
        Assert.Equal(MountState.Draining, rig.Snapshot("beta").State);
        var heldBackIssue = rig.StuckIssue;
        Assert.NotNull(heldBackIssue);
        Assert.Contains("Q:", heldBackIssue.Detail);

        await StepToAsync(rig, firstRestartAt + TimeSpan.FromMinutes(10) + RetrySlack);
        Assert.Equal(2, rig.RestartRequests);
        await rig.WaitForRestartCallsAsync(2);
    }

    /// <summary>Bug caught: a host removed from the config while its drain is stuck leaving the issue up
    /// forever (the host vanishes from the set the issue is computed over without a refresh), or being
    /// dropped from supervision before its drive is confirmed gone.</summary>
    [Fact]
    public async Task A_host_removed_from_config_while_stuck_keeps_draining_and_its_issue_clears_at_the_confirmation()
    {
        var alpha = HostFixtures.Persistent("alpha", drive: "P:");
        var beta = HostFixtures.Persistent("beta", drive: "Q:");
        var rig = Rig(alpha, beta);
        await rig.StartAsync();
        var escalated = await BeginStuckDrainAndEscalateAsync(rig, "alpha", "P:");
        await StepToAsync(rig, escalated + Two + RetrySlack);
        Assert.NotNull(rig.StuckIssue);

        await rig.RunAsync(() => rig.Supervisor.ConfigChangedAsync(HostFixtures.Build(HostFixtures.Global(), beta)));
        await rig.StepAsync(TimeSpan.FromSeconds(30));

        // Still being unmounted: removal does not make the drive go away.
        Assert.Equal(MountState.Draining, rig.Snapshot("alpha").State);
        Assert.NotNull(rig.StuckIssue);

        rig.Rclone.SimulateMountLost("P:");
        await rig.StepAsync(RetrySlack);

        Assert.Null(rig.TrySnapshot("alpha"));
        Assert.Null(rig.StuckIssue);
        Assert.Equal(MountState.Mounted, rig.Snapshot("beta").State);
    }

    // ------------------------------------------------------------------------------------------
    // Off the channel
    // ------------------------------------------------------------------------------------------

    /// <summary>Bug caught: the restart awaited on the supervisor channel. With a restart that takes a long
    /// time, every other host's probes, drains and commands would stop behind it.</summary>
    [Fact]
    public async Task A_restart_that_is_still_running_does_not_hold_up_the_supervisor()
    {
        var rig = Rig(HostFixtures.Persistent("alpha", drive: "P:"), HostFixtures.OnDemand("beta", drive: "Q:"));
        rig.Restarter.Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.StartAsync();
        var escalated = await BeginStuckDrainAndEscalateAsync(rig, "alpha", "P:");
        await StepToAsync(rig, escalated + Two + RetrySlack);
        await rig.WaitForRestartCallsAsync(1);

        // The restart has not finished. The loop still runs: drain retries continue and a click is served.
        var unmounts = rig.Rclone.UnmountCallCountFor("P:");
        await rig.StepAsync(TimeSpan.FromSeconds(30));
        Assert.True(rig.Rclone.UnmountCallCountFor("P:") > unmounts);

        await rig.RunAsync(() => rig.Supervisor.RequestMountAsync("beta"));
        Assert.Equal(MountState.Mounted, rig.Snapshot("beta").State);

        rig.Restarter.Gate.SetResult(true);
        rig.AssertNoGuardViolations();
    }

    /// <summary>Bug caught: the deadlock the spec names. The production restart ends in
    /// <c>OnRcloneRestartedAsync</c>, which waits for the channel; a restart awaited inside a channel step
    /// waits for itself. The drain step here is bounded, so the deadlock is a failure, not a hung run.</summary>
    [Fact]
    public async Task A_restart_that_calls_back_into_the_supervisor_does_not_deadlock()
    {
        var rig = Rig(HostFixtures.Persistent("alpha", drive: "P:"));
        var callbackDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Restarter.Inside = async () =>
        {
            await rig.Supervisor.OnRcloneRestartedAsync();
            callbackDone.TrySetResult();
        };
        await rig.StartAsync();
        var escalated = await BeginStuckDrainAndEscalateAsync(rig, "alpha", "P:");

        await StepToAsync(rig, escalated + Two + RetrySlack);
        await rig.WaitForRestartCallsAsync(1);

        // Pump the channel (the rig's test stand-in for the supervisor loop) until the callback has run.
        // Real time bounds this only as a hang guard; nothing here depends on how long it takes.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!callbackDone.Task.IsCompleted && DateTime.UtcNow < deadline)
        {
            await rig.Supervisor.DrainAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Yield();
        }

        Assert.True(callbackDone.Task.IsCompleted, "OnRcloneRestartedAsync, called from inside the restart, never completed");
        Assert.Equal(MountState.Draining, rig.Snapshot("alpha").State);
    }

    // ------------------------------------------------------------------------------------------
    // Failures of the restart itself
    // ------------------------------------------------------------------------------------------

    /// <summary>Bug caught: a restart that throws escaping as an unobserved exception or killing the loop;
    /// a failed restart treated as a confirmation; the failure not logged.</summary>
    [Fact]
    public async Task A_restart_that_throws_is_logged_and_the_drain_carries_on()
    {
        var rig = Rig(HostFixtures.Persistent("alpha", drive: "P:"), HostFixtures.OnDemand("beta", drive: "Q:"));
        var failure = new InvalidOperationException("rcd would not start (test)");
        rig.Restarter.Throws = failure;
        await rig.StartAsync();
        var escalated = await BeginStuckDrainAndEscalateAsync(rig, "alpha", "P:");
        await StepToAsync(rig, escalated + Two + RetrySlack);
        await rig.WaitForRestartCallsAsync(1);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!rig.Log.Entries.Any(e => ReferenceEquals(e.Exception, failure)) && DateTime.UtcNow < deadline)
        {
            await Task.Yield();
        }

        Assert.Contains(rig.Log.Entries, e => ReferenceEquals(e.Exception, failure) && e.Level >= LogLevel.Warning);

        var unmounts = rig.Rclone.UnmountCallCountFor("P:");
        await rig.StepAsync(TimeSpan.FromSeconds(30));
        Assert.True(rig.Rclone.UnmountCallCountFor("P:") > unmounts);
        Assert.Equal(MountState.Draining, rig.Snapshot("alpha").State);
        Assert.NotNull(rig.StuckIssue);
        await rig.RunAsync(() => rig.Supervisor.RequestMountAsync("beta"));
        Assert.Equal(MountState.Mounted, rig.Snapshot("beta").State);
    }

    /// <summary>Bug caught: a throwing restarter lookup escaping the drain step (the step dies, no retry is
    /// re-armed, and the drain stops being retried: a drive left listed with nothing trying to remove it).</summary>
    [Fact]
    public async Task A_restarter_lookup_that_throws_does_not_stop_the_drain_retries()
    {
        var rig = Rig(HostFixtures.Persistent("alpha", drive: "P:"));
        rig.FactoryThrows = new InvalidOperationException("no restarter (test)");
        await rig.StartAsync();
        var escalated = await BeginStuckDrainAndEscalateAsync(rig, "alpha", "P:");
        await StepToAsync(rig, escalated + Two + RetrySlack);

        var unmounts = rig.Rclone.UnmountCallCountFor("P:");
        await rig.StepAsync(TimeSpan.FromSeconds(60));
        Assert.True(rig.Rclone.UnmountCallCountFor("P:") - unmounts >= 6, "drain retries stopped after the restarter lookup threw");
        Assert.Equal(MountState.Draining, rig.Snapshot("alpha").State);
        Assert.NotNull(rig.StuckIssue);

        rig.Rclone.SimulateMountLost("P:");
        await rig.StepAsync(RetrySlack);
        Assert.True(rig.HadTransition("alpha", MountState.Draining, MountState.Disabled));
        Assert.Null(rig.StuckIssue);
    }

    /// <summary>Bug caught: when rclone is not managed by this process there is nothing to restart, and the
    /// stuck drain must still be visible (the issue) rather than silent.</summary>
    [Fact]
    public async Task With_no_restarter_the_issue_is_still_raised_and_the_drain_keeps_retrying()
    {
        var rig = Rig(HostFixtures.Persistent("alpha", drive: "P:"));
        rig.RestarterAvailable = false;
        await rig.StartAsync();
        var escalated = await BeginStuckDrainAndEscalateAsync(rig, "alpha", "P:");
        await StepToAsync(rig, escalated + Two + RetrySlack);

        var issue = rig.StuckIssue;
        Assert.NotNull(issue);
        Assert.Equal(HealthLevel.Degraded, issue.Severity);
        Assert.Contains("P:", issue.Detail);
        Assert.Equal(0, rig.Restarter.Calls);
        Assert.Equal(MountState.Draining, rig.Snapshot("alpha").State);
    }

    // ------------------------------------------------------------------------------------------
    // Suspend (I8): nothing while suspended; sleep is not stuck time
    // ------------------------------------------------------------------------------------------

    /// <summary>Bug caught: a restart requested while the machine is going to sleep (I8), or one fired the
    /// instant the machine wakes because the hours asleep were counted as stuck time.</summary>
    [Fact]
    public async Task No_restart_while_suspended_and_the_sleep_does_not_count_towards_the_two_minutes()
    {
        var rig = Rig(HostFixtures.Persistent("alpha", drive: "P:"));
        await rig.StartAsync();
        var escalated = await BeginStuckDrainAndEscalateAsync(rig, "alpha", "P:");
        await StepToAsync(rig, escalated + TimeSpan.FromSeconds(90));
        Assert.Equal(0, rig.RestartRequests);

        await rig.RunAsync(() => rig.Supervisor.SuspendAsync());

        // Crosses the 2-minute mark while the suspend is in force (drain retries may still run).
        await rig.StepAsync(TimeSpan.FromMinutes(5));
        Assert.Equal(0, rig.RestartRequests);

        await rig.JumpAsync(TimeSpan.FromHours(8));
        Assert.Equal(0, rig.RestartRequests);

        await rig.RunAsync(() => rig.Supervisor.ResumeAsync());
        var resumed = rig.Now;
        Assert.Equal(MountState.Draining, rig.Snapshot("alpha").State);

        await StepToAsync(rig, resumed + Two - TimeSpan.FromSeconds(1));
        Assert.Equal(0, rig.RestartRequests);

        // Counted afresh from the resume (or from a fresh escalation after it): due within one more
        // escalation timeout plus a retry.
        await rig.StepUntilAsync(() => rig.RestartRequests > 0, TimeSpan.FromSeconds(30));
        Assert.Equal(1, rig.RestartRequests);
        Assert.Equal(MountState.Draining, rig.Snapshot("alpha").State);
    }
}
