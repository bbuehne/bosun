using Bosun.Supervisor;
using static Bosun.Tests.Hosting.Independent.StartupWindow.HostSpec;

namespace Bosun.Tests.Hosting.Independent.StartupWindow;

/// <summary>
/// bs-k4yc, requirement 1: a suspend that arrives while the supervisor's start is running. From that
/// moment nothing is mounted until the resume (Invariant I8), what was up is unmounted, and what comes
/// back does so only behind probes sent after the wake (Invariant I1, ADR-017).
/// </summary>
/// <remarks>The one accepted limit is <c>bs-v3ka</c>: the drain waits for the call the start is in. It is
/// documented by <see cref="A_drive_already_up_outlasts_the_budget_while_a_probe_hangs_and_is_then_unmounted_first"/>.</remarks>
public sealed class SuspendDuringStartSpecTests
{
    /// <summary>Two persistent hosts, then the tiers a start does not mount, then a persistent one the
    /// start reaches last.</summary>
    private static readonly HostSpec[] Mixed =
    [
        Persistent("nas", "P:"),
        Persistent("media", "Q:"),
        OnDemand("scratch", "S:"),
        TerminalOnly("shell"),
        Persistent("archive", "R:"),
    ];

    /// <summary>Every kind of call the start can be inside, at the first, a middle and the last host.</summary>
    private static readonly string[] Points =
    [
        "list",
        "shallow:nas", "deep:nas", "mount:nas",
        "shallow:media", "deep:media", "mount:media",
        "shallow:scratch",
        "shallow:archive", "deep:archive", "mount:archive",
    ];

    public static TheoryData<string, string> PointsAndPowerEvents()
    {
        var data = new TheoryData<string, string>();
        foreach (var point in Points)
        {
            foreach (var events in new[] { "S", "SR", "SS", "SSR", "SRS", "SRSR", "SN", "SNR" })
            {
                data.Add(point, events);
            }
        }

        return data;
    }

    /// <param name="point">Where the start is held.</param>
    /// <param name="events">S suspend, R resume, N network change.</param>
    [Theory]
    [MemberData(nameof(PointsAndPowerEvents))]
    public async Task The_last_power_event_decides_what_is_up(string point, string events)
    {
        await using var world = new StartupWorld(Mixed);
        var hold = await world.StartHeldAtAsync(point);

        foreach (var e in events)
        {
            switch (e)
            {
                case 'S':
                    await world.SuspendAsync();
                    break;
                case 'R':
                    world.Resume();
                    break;
                case 'N':
                    world.Events.RaiseNetworkAddressChanged();
                    break;
            }
        }

        await world.FinishStartAsync(hold);
        world.AssertMatchesLatestInputs();

        if (world.Asleep)
        {
            // Every timer the start or the drain left behind fires. None of them may mount anything.
            await world.SettleAsync();
            world.AssertMatchesLatestInputs();
            Assert.Empty(world.DrivesUp());

            world.Resume();
            await world.QuiesceAsync();
            world.AssertMatchesLatestInputs();
        }

        Assert.Equal(["P:", "Q:", "R:"], world.DrivesUp());
    }

    [Theory]
    [InlineData("list", "")]
    [InlineData("shallow:nas", "nas")]
    [InlineData("deep:nas", "nas")]
    [InlineData("mount:nas", "nas")]
    [InlineData("deep:media", "nas media")]
    [InlineData("shallow:scratch", "nas media scratch")]
    public async Task The_start_begins_no_further_host_once_a_suspend_has_arrived(string point, string begun)
    {
        // Each further unreachable host would add its whole probe timeout to the suspend's wait.
        await using var world = new StartupWorld(Mixed);
        var hold = await world.StartHeldAtAsync(point);

        await world.SuspendAsync();
        await world.FinishStartAsync(hold);

        Assert.Equal(begun, string.Join(' ', world.Tape.Of(Happened.ShallowProbe).Select(e => e.Host)));
    }

    [Fact]
    public async Task A_deep_probe_that_passes_after_the_suspend_sends_no_mount_and_is_not_a_failed_mount()
    {
        await using var world = new StartupWorld(Mixed);
        var hold = await world.StartHeldAtAsync("deep:nas");

        await world.SuspendAsync();
        await world.FinishStartAsync(hold);

        Assert.Empty(world.Tape.Of(Happened.MountSent));
        var nas = world.Snapshot("nas");
        Assert.Equal(MountState.Disabled, nas.State);
        Assert.Equal(0, nas.ConsecutiveMountFailures);
        Assert.Null(nas.LastMountFailureReason);
    }

    [Fact]
    public async Task A_mount_in_flight_when_the_suspend_arrives_completes_and_is_taken_down_with_the_others()
    {
        await using var world = new StartupWorld(Mixed);
        var hold = await world.StartHeldAtAsync("mount:media");
        Assert.Equal(["P:"], world.DrivesUp());

        await world.SuspendAsync();
        await world.FinishStartAsync(hold);

        // It did come up (rcd cannot be told to stop), so one unmount for each drive is the only right answer.
        Assert.Contains(world.Tape.Of(Happened.MountDone), e => e.Drive == "Q:");
        Assert.Equal(["P:", "Q:"], world.Tape.Of(Happened.Unmount).Select(e => e.Drive!).Order(StringComparer.Ordinal));
        Assert.Empty(world.DrivesUp());
        world.AssertSafety();
    }

    [Fact]
    public async Task A_drive_already_up_outlasts_the_budget_while_a_probe_hangs_and_is_then_unmounted_first()
    {
        // bs-v3ka, known and accepted: documented here, not approved. The first group of assertions describes
        // the limit and is expected to change when it is lifted; the second group must hold either way.
        await using var world = new StartupWorld(Mixed);
        var hold = await world.StartHeldAtAsync("shallow:media");

        // Returns only once Windows would have its thread back, so the budget does bound the handler.
        await world.SuspendAsync();
        var suspended = world.Tape.Count;

        Assert.Equal(["P:"], world.DrivesUp());
        Assert.Equal(MountState.Mounted, world.State("nas"));
        Assert.False(world.Start.IsCompleted);

        await world.FinishStartAsync(hold);

        // The probe that was in flight returns, and the very next call to anything is the unmount.
        var after = world.Tape.Entries.Skip(suspended).ToList();
        Assert.Equal([Happened.ShallowProbe, Happened.Unmount], after.Take(2).Select(e => e.What));
        Assert.Equal("P:", after[1].Drive);
        Assert.Empty(world.DrivesUp());
    }

    [Theory]
    [InlineData("shallow:media")]
    [InlineData("deep:media")]
    [InlineData("mount:media")]
    public async Task A_night_asleep_with_the_start_still_held_ends_with_everything_back(string point)
    {
        // The machine sleeps inside the start: eight hours pass on the supervisor's clock before the held
        // call returns, so the suspend budget and every timer of the mounted host are long overdue when
        // the suspend is finally handled.
        await using var world = new StartupWorld(Mixed);
        var hold = await world.StartHeldAtAsync(point);

        await world.SuspendAsync();
        world.SupervisorTime.Advance(TimeSpan.FromHours(8));
        world.Resume();
        await world.FinishStartAsync(hold);

        world.AssertMatchesLatestInputs();
        Assert.Equal(["P:", "Q:", "R:"], world.DrivesUp());
    }

    [Fact]
    public async Task A_host_that_was_dark_during_the_start_is_probed_again_at_the_resume()
    {
        await using var world = new StartupWorld(Mixed);
        world.Probe.SetReachable(Mixed[1].Hostname, false);
        var hold = await world.StartHeldAtAsync("shallow:media");

        await world.SuspendAsync();
        await world.FinishStartAsync(hold);
        Assert.Equal(MountState.Unreachable, world.State("media"));

        world.Probe.SetReachable(Mixed[1].Hostname, true);
        world.Resume();
        await world.QuiesceAsync();

        // No clock advance: the resume must not wait for the backoff ladder.
        world.AssertMatchesLatestInputs();
        Assert.Equal(MountState.Mounted, world.State("media"));
    }

    [Fact]
    public async Task A_host_that_went_dark_while_asleep_stays_down_after_the_resume()
    {
        // The probe that authorised the first mount is no evidence for a second.
        await using var world = new StartupWorld(Mixed);
        var hold = await world.StartHeldAtAsync("shallow:media");

        await world.SuspendAsync();
        world.Probe.SetReachable(Mixed[0].Hostname, false);
        world.Resume();
        await world.FinishStartAsync(hold);

        world.AssertMatchesLatestInputs();
        Assert.Equal(["Q:", "R:"], world.DrivesUp());
        Assert.Single(world.Tape.Of(Happened.MountSent, "nas"));
    }

    [Fact]
    public async Task A_mount_left_by_an_earlier_run_is_unmounted_when_the_suspend_arrives_before_the_first_host()
    {
        // Held at mount/listmounts, before the start has even learned of the drive it is about to adopt.
        await using var world = new StartupWorld(Mixed);
        world.Rclone.SurviveFromAnEarlierRun(Mixed[0]);
        var hold = await world.StartHeldAtAsync("list");
        Assert.Equal(["P:"], world.DrivesUp());

        await world.SuspendAsync();
        await world.FinishStartAsync(hold);

        world.AssertMatchesLatestInputs();
        Assert.Empty(world.DrivesUp());
        Assert.Empty(world.Tape.Of(Happened.MountSent));

        world.Resume();
        await world.QuiesceAsync();
        world.AssertMatchesLatestInputs();
    }

    // ------------------------------------------------------------------------------------------
    // A suspend together with something else
    // ------------------------------------------------------------------------------------------

    /// <param name="events">S suspend, R resume, r rclone is restarted, f it is restarted and does not come
    /// up, c it crashes, h its own retry brings it up.</param>
    /// <param name="rcloneDownAtStart">rclone's first launch fails, so nothing is up when the start is held.</param>
    [Theory]
    [InlineData("Sfh", false)]
    [InlineData("Sr", false)]
    [InlineData("Sch", false)]
    [InlineData("fSh", false)]
    [InlineData("fhS", false)]
    [InlineData("rS", false)]
    [InlineData("SfhR", false)]
    [InlineData("SfRh", false)]
    [InlineData("fSRh", false)]
    [InlineData("SRfh", false)]
    [InlineData("Sf", false)]
    [InlineData("Sh", true)]
    [InlineData("hS", true)]
    [InlineData("ShSc", true)]
    [InlineData("ShR", true)]
    [InlineData("SRh", true)]
    public async Task An_rclone_fault_or_recovery_opens_no_way_to_a_mount_while_suspended(string events, bool rcloneDownAtStart)
    {
        await using var world = new StartupWorld(Mixed);
        world.Rclone.Launches = rcloneDownAtStart ? RcdLaunch.Fail : RcdLaunch.Succeed;
        var hold = await world.StartHeldAtAsync("shallow:media");

        foreach (var e in events)
        {
            switch (e)
            {
                case 'S':
                    await world.SuspendAsync();
                    break;
                case 'R':
                    world.Resume();
                    break;
                case 'r':
                    await world.RestartRcloneAsync();
                    break;
                case 'f':
                    await world.RestartRcloneAsync(RcdLaunch.Fail);
                    break;
                case 'c':
                    await world.CrashRcloneAsync();
                    break;
                case 'h':
                    await world.RetryRcloneAsync();
                    break;
            }
        }

        await world.FinishStartAsync(hold);
        await world.SettleAsync();
        world.AssertMatchesLatestInputs();

        if (world.Asleep)
        {
            Assert.Empty(world.DrivesUp());
            world.Resume();
        }

        if (!world.Rclone.Alive)
        {
            await world.RetryRcloneAsync();
        }

        await world.SettleAsync();
        world.AssertMatchesLatestInputs();
        Assert.Equal(["P:", "Q:", "R:"], world.DrivesUp());
    }

    public static TheoryData<string, string> OrdersAndEdits()
    {
        var data = new TheoryData<string, string>();
        foreach (var order in new[] { "SE", "ES", "SER", "ESR", "SRE" })
        {
            foreach (var edit in Edits.Names)
            {
                data.Add(order, edit);
            }
        }

        return data;
    }

    /// <param name="order">S suspend, R resume, E the edit.</param>
    /// <param name="edit">A name from <see cref="Edits"/>.</param>
    [Theory]
    [MemberData(nameof(OrdersAndEdits))]
    public async Task A_config_change_around_a_suspend_is_applied_and_mounts_nothing_before_the_resume(string order, string edit)
    {
        await using var world = new StartupWorld(Edits.Before);
        var hold = await world.StartHeldAtAsync("shallow:media");

        foreach (var e in order)
        {
            switch (e)
            {
                case 'S':
                    await world.SuspendAsync();
                    break;
                case 'R':
                    world.Resume();
                    break;
                case 'E':
                    world.Publish(Edits.After(edit));
                    break;
            }
        }

        await world.FinishStartAsync(hold);
        world.AssertMatchesLatestInputs();

        if (world.Asleep)
        {
            Assert.Empty(world.DrivesUp());
            world.Resume();
            await world.QuiesceAsync();
            world.AssertMatchesLatestInputs();
        }
    }
}
