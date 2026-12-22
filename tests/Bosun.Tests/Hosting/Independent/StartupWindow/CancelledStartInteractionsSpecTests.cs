using Bosun.Rclone.Process;
using static Bosun.Tests.Hosting.Independent.StartupWindow.HostSpec;

namespace Bosun.Tests.Hosting.Independent.StartupWindow;

/// <summary>
/// bs-xpx3 (ADR-012 amendment 3, item 3): a cancelled start together with something else that is going on. No
/// shutdown follows it in any of these tests unless one is named: what the cancellation leaves is final, so no
/// drive is up, no rcd runs, and nothing that still arrives has any effect.
/// </summary>
public sealed class CancelledStartInteractionsSpecTests
{
    private static readonly HostSpec[] Hosts =
        [Persistent("nas", "P:"), Persistent("media", "Q:"), OnDemand("scratch", "S:"), Persistent("archive", "R:")];

    /// <summary><b>Catches:</b> events that were queued behind the start when it was cancelled and are still carried
    /// out: a resume that mounts, an edit that mounts, or a suspend of which the unmount no longer gets through
    /// while the drive stays up.</summary>
    /// <param name="point">Where the start is.</param>
    /// <param name="events">S suspend, R resume, N network change, E an edit that adds a host, r rclone restarts.</param>
    [Theory]
    [InlineData("shallow:media", "S")]
    [InlineData("shallow:media", "SR")]
    [InlineData("deep:media", "SR")]
    [InlineData("mount:media", "S")]
    [InlineData("mount:media", "SR")]
    [InlineData("list", "SRN")]
    [InlineData("mount:media", "E")]
    [InlineData("shallow:scratch", "ENr")]
    [InlineData("mount:nas", "r")]
    public async Task What_was_queued_behind_the_start_does_not_outlive_its_cancellation(string point, string events)
    {
        await using var world = new StartupWorld(Hosts);
        using var cancel = new CancellationTokenSource();
        var hold = await world.StartHeldAtAsync(point, cancel.Token);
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
                case 'E':
                    world.Publish([.. Hosts, Persistent("lab", "T:")]);
                    break;
                case 'r':
                    await world.RestartRcloneAsync();
                    break;
            }
        }

        await cancel.CancelAsync();
        hold.Release();

        // A suspend that cut the start's probe may have let the start finish before it could be cancelled; then the
        // application is running, and this test has nothing to say about it.
        try
        {
            await world.Start.WaitAsync(StartupWorld.Guard);
            Assert.True(events.Contains('S') && point.Split(':')[0] is "shallow" or "deep", world.Explain("the start was not cancelled"));
        }
        catch (OperationCanceledException)
        {
            await AssertGoneForGoodAsync(world);
        }
    }

    /// <summary><b>Catches:</b> a remote that is confirmed only after the cancellation (its write was in flight) and
    /// then lets its host mount.</summary>
    [Fact]
    public async Task A_remote_confirmed_after_the_cancellation_mounts_nothing()
    {
        await using var world = new StartupWorld(Hosts);
        using var cancel = new CancellationTokenSource();
        var provisioning = world.Checkpoints.Arm("provision:nas", deaf: true);
        await world.StartHeldAtAsync("shallow:media", cancel.Token);
        await world.ReachAsync(provisioning);

        await cancel.CancelAsync();
        provisioning.Release();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => world.Start.WaitAsync(StartupWorld.Guard));

        await AssertGoneForGoodAsync(world);
        Assert.Empty(world.Tape.Of(Happened.MountSent, "nas"));
    }

    /// <summary><b>Catches:</b> an rcd that is brought up by its own retry five seconds after the application gave
    /// up starting, when the first launch had failed.</summary>
    [Fact]
    public async Task A_cancelled_start_whose_rclone_had_not_come_up_never_brings_it_up()
    {
        await using var world = new StartupWorld(Hosts);
        using var cancel = new CancellationTokenSource();
        world.Rclone.Launches = RcdLaunch.Fail;
        await world.StartHeldAtAsync("shallow:media", cancel.Token);
        await world.RcloneTime.WhenActiveTimerCountAtLeastAsync(1).WaitAsync(StartupWorld.Guard);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => world.Start.WaitAsync(StartupWorld.Guard));
        world.Rclone.Launches = RcdLaunch.Succeed;

        await AssertGoneForGoodAsync(world);
        Assert.Empty(world.Tape.Of(Happened.RcdLaunched));
    }

    /// <summary><b>Catches:</b> a drive of an earlier run that the start had adopted, and that nobody supervises any
    /// more after the cancellation.</summary>
    [Theory]
    [InlineData("list")]
    [InlineData("shallow:media")]
    public async Task A_drive_from_an_earlier_run_goes_with_the_cancelled_start(string point)
    {
        await using var world = new StartupWorld(Hosts);
        world.Rclone.SurviveFromAnEarlierRun(Hosts[0]);
        using var cancel = new CancellationTokenSource();
        await world.StartHeldAtAsync(point, cancel.Token);
        Assert.Equal(["P:"], world.DrivesUp());

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => world.Start.WaitAsync(StartupWorld.Guard));

        await AssertGoneForGoodAsync(world);
    }

    /// <summary><b>Catches:</b> a token that goes on meaning "tear down" once the start is done: the drives would go
    /// and the suspend handling with them, in an application that is running.</summary>
    [Fact]
    public async Task Cancelling_after_the_start_has_finished_changes_nothing()
    {
        await using var world = new StartupWorld(Hosts);
        using var cancel = new CancellationTokenSource();
        world.BeginStart(cancel.Token);
        await world.FinishStartAsync();

        await cancel.CancelAsync();
        await world.QuiesceAsync();

        world.AssertMatchesLatestInputs();
        Assert.Equal(["P:", "Q:", "R:"], world.DrivesUp());
        await world.SuspendAsync();
        await world.QuiesceAsync();
        world.AssertMatchesLatestInputs();
        Assert.Empty(world.DrivesUp());
        world.Resume();
        await world.QuiesceAsync();
        world.AssertMatchesLatestInputs();
    }

    /// <summary><b>Catches:</b> a shutdown and a cancellation that arrive together, of which each leaves the rest of
    /// the teardown to the other, or that wait for each other.</summary>
    /// <param name="stopFirst">Which of the two comes first.</param>
    /// <param name="point">Where the start is held; the call is never released by the test.</param>
    [Theory]
    [InlineData(true, "shallow:media")]
    [InlineData(false, "shallow:media")]
    [InlineData(true, "mount:media")]
    [InlineData(false, "mount:media")]
    [InlineData(true, "list")]
    [InlineData(false, "list")]
    public async Task A_shutdown_and_a_cancellation_at_the_same_time_end_with_everything_gone(bool stopFirst, string point)
    {
        await using var world = new StartupWorld(Hosts);
        using var cancel = new CancellationTokenSource();
        await world.StartHeldAtAsync(point, cancel.Token);
        using var deadline = new CancellationTokenSource();

        var stop = Task.CompletedTask;
        if (stopFirst)
        {
            stop = world.StopAsync(deadline.Token);
        }

        await cancel.CancelAsync();
        if (!stopFirst)
        {
            stop = world.StopAsync(deadline.Token);
        }

        await deadline.CancelAsync();
        await stop;
        await Task.WhenAny(world.Start).WaitAsync(StartupWorld.Guard);

        // A shutdown whose deadline had passed may return before the teardown the cancellation began is over.
        await world.StopAsync();
        await AssertGoneForGoodAsync(world);
    }

    private static async Task AssertGoneForGoodAsync(StartupWorld world)
    {
        Assert.False(world.Events.HasSubscribers);
        Assert.Empty(StartupWorld.ProductionSubscribers(world.ConfigStore, "ConfigChanged"));
        Assert.True(world.DrivesUp().Count == 0, world.Explain("a drive is up"));
        Assert.False(world.Rclone.Alive);
        Assert.Equal(RcloneProcessStatus.Stopped, world.RcloneService.Status);

        await world.QuiesceAsync();
        var calls = world.Tape.Entries.Count(e => e.What != Happened.ConfigPublished);
        world.Publish([.. Hosts, Persistent("spare", "U:")]);
        Assert.False(await world.RcloneService.RestartAsync());
        world.RcloneTime.Advance(TimeSpan.FromMinutes(1));
        world.SupervisorTime.Advance(TimeSpan.FromHours(1));
        await world.QuiesceAsync();
        Assert.True(calls == world.Tape.Entries.Count(e => e.What != Happened.ConfigPublished), world.Explain($"something was still called ({calls})"));
        Assert.Empty(world.DrivesUp());
    }
}
