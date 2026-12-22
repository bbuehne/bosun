using static Bosun.Tests.Hosting.Independent.StartupWindow.HostSpec;

namespace Bosun.Tests.Hosting.Independent.StartupWindow;

/// <summary>
/// A start that is cancelled and not (yet) followed by a shutdown: nothing of Bosun's stays subscribed, no
/// mount is sent any more and no drive is up (Invariant I8: nothing would take it down for a suspend).
/// Not reachable today: App.xaml.cs passes no token to the start, and always stops the host on exit.
/// </summary>
public sealed class CancelledStartSpecTests
{
    private static readonly HostSpec[] Hosts =
        [Persistent("nas", "P:"), Persistent("media", "Q:"), OnDemand("scratch", "S:"), Persistent("archive", "R:")];

    public static TheoryData<string> Points =>
        ["list", "shallow:nas", "deep:nas", "mount:nas", "shallow:media", "deep:media", "mount:media", "shallow:scratch", "mount:archive"];

    [Theory]
    [MemberData(nameof(Points))]
    public async Task A_cancelled_start_mounts_nothing_once_its_suspend_handling_is_gone(string point)
    {
        // Cancelling detaches the system events. A drive that came up after that could not be taken down
        // by a suspend (Invariant I8), so from the cancellation on no mount may be sent, and none may stay.
        await using var world = new StartupWorld(Hosts);
        using var cancel = new CancellationTokenSource();
        var hold = await world.StartHeldAtAsync(point, cancel.Token);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => world.Start.WaitAsync(StartupWorld.Guard));
        var cancelled = world.Tape.Count;

        hold.Release();
        await world.QuiesceAsync();

        Assert.True(
            world.Tape.Entries.Skip(cancelled).All(e => e.What != Happened.MountSent),
            world.Explain($"mount/mount was sent after the start was cancelled (tape position {cancelled})"));
        Assert.True(world.DrivesUp().Count == 0, world.Explain("a drive is up after the start was cancelled"));
    }

    [Fact]
    public async Task A_cancelled_start_leaves_nothing_of_Bosuns_subscribed()
    {
        // ADR-012's amendment, decision 4: it "detaches everything the sequence attached". Whatever is left
        // on ConfigChanged goes on reacting to edits of hosts.toml in an application that gave up starting.
        await using var world = new StartupWorld(Hosts);
        using var cancel = new CancellationTokenSource();
        await world.StartHeldAtAsync("shallow:media", cancel.Token);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => world.Start.WaitAsync(StartupWorld.Guard));

        AssertDetached(world);
        Assert.Empty(StartupWorld.ProductionSubscribers(world.ConfigStore, "ConfigChanged"));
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
}
