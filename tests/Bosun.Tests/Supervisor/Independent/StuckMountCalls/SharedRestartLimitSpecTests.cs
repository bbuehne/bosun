using Bosun.Repair;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor.Independent.StuckMountCalls;

/// <summary>
/// bs-92d: "one per 10 minutes, shared with bs-7nc". One record of the last automatic restart serves both
/// triggers, in either order. The one held back keeps its issue, which says why, and is requested on the
/// first timeout (or, for a drain, the first 5-second retry) after the limit lapses, if still stuck. The
/// manual Restart rclone neither starts the ten minutes nor is held back by them.
/// </summary>
/// <remarks>
/// Written from the spec by the test author, independently of the implementer's tests. Whether a restart
/// EXACTLY ten minutes after the last is allowed is not settled by the spec ("within ten minutes"); the
/// boundary tests accept either reading at that one instant and pin everything either side of it.
/// </remarks>
public sealed class SharedRestartLimitSpecTests
{
    private static readonly TimeSpan Ten = StuckMountCallsRig.TenMinutes;

    private static readonly TimeSpan RetrySlack = TimeSpan.FromSeconds(6);

    /// <summary>Bug caught: the two triggers keeping separate ten-minute records (a stuck-mount-calls restart
    /// right after a stuck-drain restart); the held-back restart never requested once the limit lapses; or
    /// requested late (not at the first timeout after the lapse); or the held-back issue not raised, or
    /// not reworded when its restart is finally requested.</summary>
    [Fact]
    public async Task A_stuck_drain_restart_holds_back_the_mount_calls_restart_until_ten_minutes_after_it()
    {
        var rig = new StuckMountCallsRig(HostFixtures.Persistent("alpha", drive: "P:"));
        await rig.StartAsync();

        // A bs-7nc stuck drain (rcd answers listmounts, but the drive stays listed) gets its restart.
        rig.StickUnmount("P:");
        await rig.StepAsync(TimeSpan.FromSeconds(3));
        var escalated = await rig.UnmountAndWaitForEscalationAsync("alpha", "P:");
        Assert.True(await rig.StepUntilAsync(() => rig.Requests.Count == 1, TimeSpan.FromMinutes(2) + RetrySlack),
            "bs-7nc's restart was never requested");
        var drainRestartAt = rig.Requests[0];
        Assert.True(drainRestartAt >= escalated + TimeSpan.FromMinutes(2));

        // The drain then confirms; with no host draining, rcd's mount lock is held.
        rig.UnstickUnmountOnNextCall("P:");
        Assert.True(await rig.StepUntilAsync(() => !rig.AnyDraining, TimeSpan.FromSeconds(10)), "drain never confirmed");
        rig.Rclone.Mode = ListMountsMode.Timeout;
        var threshold = rig.FirstTickAfter(rig.Now) + (StuckMountCallsRig.Tick * 2);
        Assert.True(threshold < drainRestartAt + Ten - StuckMountCallsRig.Tick, "test set-up: threshold must fall well inside the ten minutes");

        await rig.StepToAsync(threshold);
        Assert.NotNull(rig.Issue);
        rig.AssertRequests(1, "the third timeout, inside ten minutes of the stuck-drain restart");
        var heldBackDetail = rig.Issue.Detail;

        // Nothing until the limit lapses; then at the first timeout at or after the lapse.
        var lapse = drainRestartAt + Ten;
        await rig.StepToAsync(lapse - TimeSpan.FromSeconds(1));
        rig.AssertRequests(1, "one second before the ten minutes lapse");
        Assert.Equal(heldBackDetail, rig.Issue!.Detail);

        var latest = rig.FirstTickAfter(lapse);
        Assert.True(await rig.StepUntilAsync(() => rig.Requests.Count == 2, latest - rig.Now),
            $"no request by the first tick after the lapse ({rig.Describe(latest)}); stuck-drain restart at {rig.Describe(drainRestartAt)}");
        Assert.InRange(rig.Requests[1], lapse, latest);
        Assert.True(rig.Requests[1] == rig.FirstTickAtOrAfter(lapse) || rig.Requests[1] == latest,
            $"requested at {rig.Describe(rig.Requests[1])}, which is not a reconciliation tick");

        Assert.NotNull(rig.Issue);
        Assert.True(heldBackDetail != rig.Issue.Detail,
            "the issue still reads as held back after the restart was requested:" + Environment.NewLine + rig.IssueHistory());
    }

    /// <summary>Bug caught: the shared record not consulted by bs-7nc (a stuck-drain restart right after a
    /// stuck-mount-calls restart), or the held-back drain never getting its restart, or getting it late
    /// (not at the first 5-second retry after the lapse), or losing its issue while held back.</summary>
    [Fact]
    public async Task A_mount_calls_restart_holds_back_the_stuck_drain_restart_until_ten_minutes_after_it()
    {
        var rig = new StuckMountCallsRig(HostFixtures.Persistent("alpha", drive: "P:"));
        await rig.StartAsync();

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(3);
        rig.AssertRequests(1, "stuck mount calls");
        var mountCallsRestartAt = rig.Requests[0];

        rig.Rclone.Mode = ListMountsMode.Answer;
        await rig.StepToTickAsync(4);
        Assert.Null(rig.Issue);

        // A drain then stays stuck (rcd answers, the drive stays listed): bs-7nc's two minutes after its
        // escalation fall well inside the ten minutes.
        rig.StickUnmount("P:");
        var escalated = await rig.UnmountAndWaitForEscalationAsync("alpha", "P:");
        Assert.True(escalated + TimeSpan.FromMinutes(2) + RetrySlack < mountCallsRestartAt + Ten);

        await rig.StepToAsync(escalated + TimeSpan.FromMinutes(2) + RetrySlack);
        rig.AssertRequests(1, "bs-7nc's mark reached inside ten minutes of the mount-calls restart");
        Assert.NotNull(rig.DrainIssue);

        var lapse = mountCallsRestartAt + Ten;
        await rig.StepToAsync(lapse - TimeSpan.FromSeconds(1));
        rig.AssertRequests(1, "one second before the lapse");
        Assert.NotNull(rig.DrainIssue);

        Assert.True(await rig.StepUntilAsync(() => rig.Requests.Count == 2, RetrySlack + TimeSpan.FromSeconds(1)),
            "the held-back stuck-drain restart was not requested at the first retry after the lapse");
        Assert.InRange(rig.Requests[1], lapse, lapse + RetrySlack);
        Assert.Equal(MountState.Draining, rig.State("alpha"));
    }

    /// <summary>Back-to-back stuck-mount-calls episodes around the boundary. The first restart is at tick 3;
    /// ticks are 30 s apart, so tick 23 is exactly ten minutes later. Bug caught: a second episode's
    /// restart requested at its own threshold inside the ten minutes (the limit not applied to this
    /// trigger against itself), at tick 22 (30 s early), or not by tick 24 (late, or never).</summary>
    [Fact]
    public async Task A_second_episode_inside_ten_minutes_is_held_back_to_the_boundary()
    {
        var rig = new StuckMountCallsRig(HostFixtures.OnDemand("od", drive: "Q:"));
        await rig.StartAsync();

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(3);
        rig.AssertRequests(1, "first episode");
        Assert.Equal(rig.TickAt(3), rig.Requests[0]);

        rig.Rclone.Mode = ListMountsMode.Answer;
        await rig.StepToTickAsync(4);
        Assert.Null(rig.Issue);

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(7);
        Assert.NotNull(rig.Issue);
        rig.AssertRequests(1, "second episode's threshold, 2 minutes after the first restart");

        await rig.StepToTickAsync(22);
        rig.AssertRequests(1, "tick 22: 9 min 30 s after the first restart");

        await rig.StepToTickAsync(24);
        rig.AssertRequests(2, "tick 24: 10 min 30 s after the first restart");
        Assert.True(rig.Requests[1] == rig.TickAt(23) || rig.Requests[1] == rig.TickAt(24),
            $"requested at {rig.Describe(rig.Requests[1])}");

        await rig.StepToTickAsync(60);
        rig.AssertRequests(2, "the second episode has had its one restart");
    }

    /// <summary>Bug caught: the manual Restart rclone (which reaches the supervisor only as
    /// <c>NoteUserRequestedRcloneRestart</c> and the reconciliation after it) stamping the shared record,
    /// so a real stuck episode right after it is held back for ten minutes.</summary>
    [Fact]
    public async Task A_manual_restart_does_not_start_the_ten_minutes()
    {
        var rig = new StuckMountCallsRig(HostFixtures.OnDemand("od", drive: "Q:"));
        await rig.StartAsync();
        var manual = new ScriptedRcloneRestarter();
        var repair = Repair(rig, manual);

        await rig.StepAsync(TimeSpan.FromSeconds(5));
        await repair.RestartRcloneAsync();
        Assert.Equal(1, manual.Calls);
        await rig.RunAsync(() => rig.Supervisor.OnRcloneRestartedAsync());

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(3);
        rig.AssertRequests(1, "three timeouts 85 s after a manual restart");
        Assert.Equal(rig.TickAt(3), rig.Requests[0]);
    }

    /// <summary>Bug caught: the manual Restart rclone refused or delayed after an automatic restart, or
    /// moving the shared record to its own time (then the next held-back automatic restart is requested
    /// ten minutes after the manual one, not after the automatic one).</summary>
    [Fact]
    public async Task A_manual_restart_after_an_automatic_one_is_not_held_back_and_does_not_move_the_limit()
    {
        var rig = new StuckMountCallsRig(HostFixtures.OnDemand("od", drive: "Q:"));
        await rig.StartAsync();
        var manual = new ScriptedRcloneRestarter();
        var repair = Repair(rig, manual);

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(3);                     // automatic restart at +90 s
        rig.AssertRequests(1, "automatic");
        var automaticAt = rig.Requests[0];

        rig.Rclone.Mode = ListMountsMode.Answer;
        await rig.StepToTickAsync(4);                     // episode over
        await rig.StepToAsync(rig.TickAt(5) + TimeSpan.FromSeconds(10)); // +160 s

        await repair.RestartRcloneAsync();                // one minute after the automatic restart
        Assert.Equal(1, manual.Calls);
        await rig.RunAsync(() => rig.Supervisor.OnRcloneRestartedAsync());
        rig.AssertRequests(1, "the manual restart is not an automatic one");

        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(8);                     // threshold of a new episode
        Assert.NotNull(rig.Issue);
        rig.AssertRequests(1, "held back by the automatic restart's ten minutes");

        // Ten minutes after the automatic restart is tick 23; after the manual one it would be past tick 25.
        await rig.StepToTickAsync(24);
        rig.AssertRequests(2, "requested by ten and a half minutes after the AUTOMATIC restart");
        Assert.InRange(rig.Requests[1], automaticAt + Ten, automaticAt + Ten + StuckMountCallsRig.Tick);
    }

    private static RepairCommands Repair(StuckMountCallsRig rig, ScriptedRcloneRestarter manual) =>
        new(rig.Supervisor, () => manual, () => null, new NoPrompt(), rig.Time);

    /// <summary>No drive is mounted in these tests, so Restart rclone has nothing to confirm.</summary>
    private sealed class NoPrompt : IRepairPrompt
    {
        public Task<RepairConfirmation> ConfirmAsync(string title, string message) =>
            throw new Xunit.Sdk.XunitException($"unexpected confirmation prompt: {title}: {message}");

        public void ShowError(string title, string message) =>
            throw new Xunit.Sdk.XunitException($"unexpected error dialog: {title}: {message}");
    }
}
