using Bosun.Supervisor;
using Bosun.Tests.Hosting.Independent.StartupWindow;
using static Bosun.Tests.Hosting.Independent.StartupWindow.HostSpec;

namespace Bosun.Tests.Supervisor.Independent.RetryAndReconcile;

/// <summary>
/// bs-745r: "Unmount all &amp; re-probe" given up by its caller at every point of its work. The call in flight
/// finishes, no further host is begun, no host is lost, the supervisor's loop goes on (a caller's cancellation is
/// not a shutdown, bs-x57), and the commands behind it run: above all a suspend, which must unmount whatever
/// happens to the repair or to its own caller (I8).
/// </summary>
public sealed class AbandonedRepairSpecTests
{
    private static readonly HostSpec Nas = Persistent("nas", "P:");
    private static readonly HostSpec Media = Persistent("media", "Q:");
    private static readonly HostSpec Archive = Persistent("archive", "R:");
    private static readonly HostSpec Lab = Persistent("lab", "T:");
    private static readonly HostSpec Scratch = OnDemand("scratch", "S:");

    /// <summary>The calls a repair makes itself, in order.</summary>
    private static readonly string[] OfTheRepair =
        ["queued", "unmount:P:", "list", "unmount:Q:", "unmount:R:", "shallow:lab", "shallow:scratch"];

    /// <summary>Calls of the remounts it leads to, by which time the repair itself is over.</summary>
    private static readonly string[] OfTheRemounts = ["shallow:nas", "deep:nas", "mount:nas", "mount:archive"];

    /// <summary>media is down at these points because of the repair, so a click that says "unmount media" meets a
    /// host that is not mounted. Whether it then parks the host is not settled by the spec.</summary>
    private static readonly string[] MediaIsDown = ["unmount:Q:", "unmount:R:", "shallow:lab", "shallow:scratch"];

    /// <summary>nas, media and archive are up, lab does not answer, and scratch was never mounted.</summary>
    private static async Task<SupervisorWorld> StartedAsync()
    {
        var world = new SupervisorWorld([Nas, Media, Archive, Lab, Scratch]);
        world.Probe.SetReachable(Lab.Hostname, false);
        await world.StartedAsync();
        Assert.Equal("P: nas, Q: media, R: archive", world.Up);
        return world;
    }

    public static TheoryData<string, string> PointsAndCommands()
    {
        var data = new TheoryData<string, string>();
        foreach (var point in OfTheRepair.Concat(OfTheRemounts))
        {
            foreach (var behind in new[] { "", "S", "SR", "U", "E", "N", "A", "AS" })
            {
                data.Add(point, behind);
            }
        }

        return data;
    }

    /// <summary><b>Catches:</b> a cancellation that ends the loop or drops a command behind the repair; a host left
    /// Draining or Disabled for ever because the repair stopped before it was put back; a mount after the suspend.</summary>
    /// <param name="point">What the repair is doing when its caller gives up. The call ignores it.</param>
    /// <param name="behind">S suspend, R resume, U the user unmounts media, E media moves to another letter,
    /// N network change, A a second repair, which nobody abandons.</param>
    [Theory]
    [MemberData(nameof(PointsAndCommands))]
    public async Task Given_up_at_any_point_it_loses_no_host_and_the_commands_behind_it_run(string point, string behind)
    {
        await using var world = await StartedAsync();
        using var caller = new CancellationTokenSource();
        var release = point == "queued" ? world.Block() : null;
        var hold = release is null ? world.Checkpoints.Arm(point, deaf: true) : null;
        var repair = world.Supervisor.RepairAllAsync(caller.Token);
        if (hold is not null)
        {
            await world.ReachAsync(hold);
        }

        await caller.CancelAsync();
        var commands = behind.Select(c => (Command: c, Task: Raise(world, c))).ToList();
        release?.SetResult();
        hold?.Release();
        await world.QuiesceAsync();

        await Task.WhenAny(repair).WaitAsync(SupervisorWorld.Guard);
        Assert.True(
            OfTheRepair.Contains(point) ? repair.IsCanceled : repair.IsCompletedSuccessfully,
            world.Explain($"the repair is {repair.Status}"));
        foreach (var (command, task) in commands)
        {
            await Task.WhenAny(task).WaitAsync(SupervisorWorld.Guard);

            // A repair behind which a suspend is waiting says that it did not start.
            Assert.True(
                behind == "AS" && command == 'A' ? task.Exception?.InnerException is RepairRefusedException : task.IsCompletedSuccessfully,
                world.Explain($"{command} is {task.Status}: {task.Exception?.InnerException}"));
        }

        world.AssertRules();
        if (point == "queued" && behind.Length == 0)
        {
            Assert.Equal(0, world.Sent(Happened.Unmount));
        }

        if (world.Asleep)
        {
            Assert.Equal("", world.Up);
            await world.QuiesceAsync(world.Resume());
        }

        HashSet<string> media = ["media"];
        var parked = behind == "U" && !MediaIsDown.Contains(point) ? media : null;
        var undecided = behind == "U" && MediaIsDown.Contains(point) ? media : null;
        world.AssertAtRest(parked, undecided);

        world.Probe.SetReachable(Lab.Hostname, true);
        await world.PassAsync(TimeSpan.FromMinutes(6));
        world.AssertAtRest(parked, undecided);
        await world.AssertQuietForTenMinutesAsync();
    }

    /// <summary><b>Catches:</b> a repair that goes on to the next host after its caller has left. The hosts it had
    /// not reached keep their drives, untouched.</summary>
    [Theory]
    [InlineData("unmount:P:", 1)]
    [InlineData("unmount:Q:", 2)]
    [InlineData("unmount:R:", 3)]
    public async Task The_hosts_it_had_not_reached_keep_their_drives(string point, int drained)
    {
        await using var world = await StartedAsync();
        using var caller = new CancellationTokenSource();
        var hold = world.Checkpoints.Arm(point, deaf: true);
        var repair = world.Supervisor.RepairAllAsync(caller.Token);
        await world.ReachAsync(hold);

        await caller.CancelAsync();
        hold.Release();
        await world.QuiesceAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repair);
        Assert.Equal(new[] { "P:", "Q:", "R:" }.Take(drained), world.Tape.Of(Happened.Unmount).Select(e => e.Drive!));
        world.AssertAtRest();
    }

    /// <summary><b>Catches:</b> the rule "a command whose caller has gone does not run" made general: a suspend whose
    /// caller has stopped waiting (Windows gives it two seconds) must still unmount (I8).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_suspend_whose_caller_has_gone_still_unmounts_behind_an_abandoned_repair(bool goneBeforeTheCall)
    {
        await using var world = await StartedAsync();
        using var caller = new CancellationTokenSource();
        var release = world.Block();
        var repair = world.Supervisor.RepairAllAsync(caller.Token);
        if (goneBeforeTheCall)
        {
            await caller.CancelAsync();
        }

        var suspend = world.Suspend(caller.Token);
        await caller.CancelAsync();
        release.SetResult();
        await world.QuiesceAsync();
        await Task.WhenAny(Task.WhenAll(repair, suspend)).WaitAsync(SupervisorWorld.Guard);

        world.AssertRules();
        Assert.Equal("", world.Up);
        await world.QuiesceAsync(world.Resume());
        world.AssertAtRest();
        Assert.Equal("P: nas, Q: media, R: archive", world.Up);
    }

    /// <summary><b>Catches:</b> a drain that a given-up repair began, that rclone does not confirm, and that nobody
    /// retries any more because the command it belonged to is gone.</summary>
    [Fact]
    public async Task A_drain_the_abandoned_repair_left_unconfirmed_is_still_finished_and_the_host_comes_back()
    {
        await using var world = await StartedAsync();
        using var caller = new CancellationTokenSource();
        world.Rclone.Stick("P:");
        var hold = world.Checkpoints.Arm("unmount:P:", deaf: true);
        var repair = world.Supervisor.RepairAllAsync(caller.Token);
        await world.ReachAsync(hold);
        await caller.CancelAsync();
        hold.Release();
        await world.QuiesceAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repair);
        Assert.Equal(MountState.Draining, world.State("nas"));

        await world.PassAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, world.Sent(Happened.MountSent, "nas"));
        world.Rclone.UnstickAll();
        await world.PassAsync(TimeSpan.FromSeconds(5));

        world.AssertAtRest();
        Assert.Equal("P: nas, Q: media, R: archive", world.Up);
    }

    private static Task Raise(SupervisorWorld world, char c) => c switch
    {
        'S' => world.Suspend(),
        'R' => world.Resume(),
        'U' => world.Supervisor.RequestUnmountAsync("media"),
        'E' => world.Edit("media", h => h! with { Drive = "V:" }),
        'N' => world.Supervisor.NetworkChangedAsync(),
        'A' => world.Supervisor.RepairAllAsync(),
        _ => throw new ArgumentOutOfRangeException(nameof(c)),
    };
}
