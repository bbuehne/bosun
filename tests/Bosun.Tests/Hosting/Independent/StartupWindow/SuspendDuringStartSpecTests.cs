using Bosun.Supervisor;
using static Bosun.Tests.Hosting.Independent.StartupWindow.HostSpec;

namespace Bosun.Tests.Hosting.Independent.StartupWindow;

/// <summary>
/// bs-k4yc, requirement 1: a suspend that arrives while the supervisor's start is running. From that
/// moment nothing is mounted until the resume (Invariant I8), what was up is unmounted, and what comes
/// back does so only behind probes sent after the wake (Invariant I1, ADR-017).
/// </summary>
/// <remarks>The limit that remains of <c>bs-v3ka</c>: a call the suspend cannot cancel (the listing of mounts a
/// start adopts from, a <c>mount/mount</c> already sent) is still waited for. The probes of the start are cancelled,
/// see <see cref="A_drive_already_up_is_unmounted_at_once_while_a_probe_hangs_and_the_start_ends"/>.</remarks>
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

    [Theory]
    [InlineData("shallow:media")]
    [InlineData("deep:media")]
    public async Task A_drive_already_up_is_unmounted_at_once_while_a_probe_hangs_and_the_start_ends(string point)
    {
        // bs-v3ka, closed: the suspend cancels the probe the start is in, so the drive an earlier host of the
        // same start mounted is taken down inside the budget instead of after the probe. The held call is never
        // released: only the suspend ends it.
        await using var world = new StartupWorld(Mixed);
        await world.StartHeldAtAsync(point);
        Assert.Equal(["P:"], world.DrivesUp());

        await world.SuspendAsync();
        await world.Start.WaitAsync(StartupWorld.Guard);
        await world.QuiesceAsync();

        Assert.Empty(world.DrivesUp());
        // media's own drive may be unmounted first when the deep probe was cut (the abandoned mount is drained
        // like any other, a no-op for a mount never sent): what matters is that P: went too, with no probe released.
        Assert.Contains("P:", world.Tape.Of(Happened.Unmount).Select(e => e.Drive));
        world.AssertSafety();
        Assert.Equal(MountState.Disabled, world.State("media"));
        Assert.Empty(world.Tape.Of(Happened.MountSent, "media"));
    }

    [Fact]
    public async Task A_drive_the_start_adopted_is_unmounted_even_though_the_listing_of_mounts_is_not_cancelled()
    {
        // What a suspend cannot cancel (the listing the adoption waits for, a mount/mount in flight) is still
        // waited for, and drained behind: the accepted limit that remains of bs-v3ka.
        await using var world = new StartupWorld(Mixed);
        world.Rclone.SurviveFromAnEarlierRun(Mixed[0]);
        var hold = await world.StartHeldAtAsync("list");

        await world.SuspendAsync();
        Assert.False(world.Start.IsCompleted);
        Assert.Equal(["P:"], world.DrivesUp());

        await world.FinishStartAsync(hold);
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

        // The suspend cancelled the probe (bs-v3ka): its answer is discarded, so the host is not Unreachable but
        // still waiting for its first probe, which the resume sends.
        Assert.Equal(MountState.Disabled, world.State("media"));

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
