using Bosun.Rclone.Process;
using static Bosun.Tests.Hosting.Independent.StartupWindow.HostSpec;

namespace Bosun.Tests.Hosting.Independent.StartupWindow;

/// <summary>
/// bs-k4yc, requirement 4: a shutdown while the supervisor's start is running, on its own or after the
/// start was cancelled, leaves no subscription behind and no drive up. A cancelled start that no shutdown
/// follows is in <c>CancelledStartSpecTests</c>.
/// </summary>
/// <remarks>Bosun does not unmount one by one at exit: rcd is stopped and its mounts go with it. The world
/// models that, so "no drive up" here means that rcd really was stopped after the last mount.</remarks>
public sealed class ShutdownDuringStartSpecTests
{
    private static readonly HostSpec[] Hosts =
        [Persistent("nas", "P:"), Persistent("media", "Q:"), OnDemand("scratch", "S:"), Persistent("archive", "R:")];

    public static TheoryData<string> Points =>
        ["list", "shallow:nas", "deep:nas", "mount:nas", "shallow:media", "deep:media", "mount:media", "shallow:scratch", "mount:archive"];

    [Theory]
    [MemberData(nameof(Points))]
    public async Task A_shutdown_during_the_start_leaves_nothing_subscribed_and_nothing_up(string point)
    {
        await using var world = new StartupWorld(Hosts);
        var hold = await world.StartHeldAtAsync(point);

        // Detached at once: an event during the rest of the shutdown must not reach the supervisor.
        var stop = world.StopAsync();
        AssertDetached(world);

        hold.Release();
        await world.Start.WaitAsync(StartupWorld.Guard);
        await stop;

        await AssertGoneForGoodAsync(world);
    }

    [Theory]
    [MemberData(nameof(Points))]
    public async Task A_shutdown_whose_deadline_passes_while_the_start_hangs_still_takes_the_drives_down(string point)
    {
        // The held call never returns on its own; only the deadline ends the wait for the supervisor.
        await using var world = new StartupWorld(Hosts);
        await world.StartHeldAtAsync(point);
        using var deadline = new CancellationTokenSource();

        var stop = world.StopAsync(deadline.Token);
        Assert.False(stop.IsCompleted);
        await deadline.CancelAsync();
        await stop;
        await world.Start.WaitAsync(StartupWorld.Guard);

        await AssertGoneForGoodAsync(world);
    }

    [Theory]
    [MemberData(nameof(Points))]
    public async Task A_suspend_then_a_shutdown_mounts_nothing_after_the_suspend(string point)
    {
        await using var world = new StartupWorld(Hosts);
        var hold = await world.StartHeldAtAsync(point);

        await world.SuspendAsync();
        var stop = world.StopAsync();
        hold.Release();
        await world.Start.WaitAsync(StartupWorld.Guard);
        await stop;

        world.AssertSafety();
        await AssertGoneForGoodAsync(world);
    }

    [Theory]
    [MemberData(nameof(Points))]
    public async Task A_cancelled_start_followed_by_the_hosts_shutdown_leaves_nothing_subscribed_and_nothing_up(string point)
    {
        // What the generic host does when Bosun is closed while it is starting: it cancels the start, then
        // stops the service.
        await using var world = new StartupWorld(Hosts);
        using var cancel = new CancellationTokenSource();
        var hold = await world.StartHeldAtAsync(point, cancel.Token);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => world.Start.WaitAsync(StartupWorld.Guard));
        AssertDetached(world);

        var stop = world.StopAsync();
        hold.Release();
        await stop;

        await AssertGoneForGoodAsync(world);
    }

    private static void AssertDetached(StartupWorld world)
    {
        Assert.False(world.Events.HasSubscribers);
        Assert.True(world.Events.Disposed);
        Assert.DoesNotContain(StartupWorld.ProductionSubscribers(world.ConfigStore, "ConfigChanged"), IsTheOrchestrators);
        Assert.DoesNotContain(StartupWorld.ProductionSubscribers(world.RcloneService, "StatusChanged"), IsTheOrchestrators);
    }

    private static bool IsTheOrchestrators(string type) =>
        type.StartsWith("Bosun.Hosting.StartupOrchestrator", StringComparison.Ordinal);

    /// <summary>Everything that could still reach the supervisor or start an rcd is tried, and nothing answers.</summary>
    private static async Task AssertGoneForGoodAsync(StartupWorld world)
    {
        AssertDetached(world);
        Assert.Empty(StartupWorld.ProductionSubscribers(world.ConfigStore, "ConfigChanged"));
        Assert.False(world.Rclone.Alive);
        Assert.Equal(RcloneProcessStatus.Stopped, world.RcloneService.Status);
        Assert.Empty(world.DrivesUp());

        var calls = Calls(world);
        world.Publish([.. Hosts, Persistent("lab", "T:")]);
        Assert.False(await world.RcloneService.RestartAsync());
        world.RcloneTime.Advance(TimeSpan.FromMinutes(1));
        world.SupervisorTime.Advance(TimeSpan.FromHours(1));
        Assert.Equal(calls, Calls(world));
        Assert.Empty(world.DrivesUp());
    }

    private static int Calls(StartupWorld world) =>
        world.Tape.Entries.Count(e => e.What != Happened.ConfigPublished);
}
