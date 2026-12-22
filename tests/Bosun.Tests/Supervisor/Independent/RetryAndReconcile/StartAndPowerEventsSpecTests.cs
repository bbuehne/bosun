using Bosun.Supervisor;
using Bosun.Tests.Hosting.Independent.StartupWindow;
using static Bosun.Tests.Hosting.Independent.StartupWindow.HostSpec;

namespace Bosun.Tests.Supervisor.Independent.RetryAndReconcile;

/// <summary>
/// bs-j2tc and bs-v3ka (ADR-012 amendment 3, items 1 and 2) as one rule: whatever the order in which the
/// start and the power events reach the supervisor, and whatever call one of them finds the other in, nothing
/// is mounted after a suspend has arrived, nothing stays up once it is handled (Invariant I8), and after the
/// last resume every persistent host is mounted, once, behind probes sent after the wake (Invariant I1).
/// </summary>
/// <remarks>The startup-window tests raise the same events through the orchestrator, whose probes give up when
/// they are cancelled. Here the held call never does (it answers normally, after the suspend), and the
/// suspend can come before the start.</remarks>
public sealed class StartAndPowerEventsSpecTests
{
    private static readonly HostSpec Nas = Persistent("nas", "P:");
    private static readonly HostSpec Media = Persistent("media", "Q:");
    private static readonly HostSpec Scratch = OnDemand("scratch", "S:");
    private static readonly HostSpec Archive = Persistent("archive", "R:");
    private static readonly HostSpec[] Hosts = [Nas, Media, Scratch, TerminalOnly("shell"), Archive];

    /// <summary>What an earlier run left mounted.</summary>
    private static HostSpec[] Survivors(string which) => which switch
    {
        "nothing" => [],
        "own drives" => [Nas, Scratch],
        "another machine at P:" => [Persistent("stranger", "P:")],
        _ => throw new ArgumentOutOfRangeException(nameof(which)),
    };

    public static TheoryData<string, string> OrdersAndSurvivors()
    {
        var data = new TheoryData<string, string>();
        foreach (var power in new[] { "S", "SR", "SS", "SSR", "SRS", "SRSR" })
        {
            for (var at = 0; at <= power.Length; at++)
            {
                foreach (var survivors in new[] { "nothing", "own drives", "another machine at P:" })
                {
                    data.Add(power.Insert(at, "T"), survivors);
                }
            }
        }

        return data;
    }

    /// <summary><b>Catches:</b> a start that trusts its place in the queue: one that adopts or mounts although a
    /// suspend has run or is waiting, or that leaves hosts Disabled which no later resume enables.</summary>
    /// <param name="order">T the start, S suspend, R resume, all queued before any of them runs.</param>
    [Theory]
    [MemberData(nameof(OrdersAndSurvivors))]
    public async Task Whatever_is_queued_around_the_start_the_last_power_event_decides(string order, string survivors)
    {
        await using var world = new SupervisorWorld(Hosts, Survivors(survivors));
        var release = world.Block();
        foreach (var e in order)
        {
            _ = Raise(world, e);
        }

        release.SetResult();
        await world.QuiesceAsync();

        // A resume clears what no known host claims, and before the start no host is known. The persistent drive
        // comes back by its tier; whether the on-demand one is up is not claimed for that order.
        var resumedFirst = order.IndexOf('R', StringComparison.Ordinal) is >= 0 and var r && r < order.IndexOf('T', StringComparison.Ordinal);
        await AssertEndsMountedOnceAsync(world, adopted: survivors == "own drives" ? (resumedFirst ? null : true) : false);
    }

    public static TheoryData<string, string, string> PointsAndSequences()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var events in new[] { "S", "SR", "SRS", "SRSR", "SNR", "SRN" })
        {
            foreach (var point in new[] { "list", "shallow:nas", "deep:nas", "mount:nas", "shallow:media", "deep:media", "mount:media", "shallow:scratch", "deep:archive", "mount:archive" })
            {
                data.Add("nothing", point, events);
            }

            foreach (var point in new[] { "list", "shallow:media", "deep:media", "mount:media", "shallow:archive" })
            {
                data.Add("own drives", point, events);
            }

            foreach (var point in new[] { "list", "unmount:P:", "shallow:nas", "deep:nas", "mount:archive" })
            {
                data.Add("another machine at P:", point, events);
            }
        }

        return data;
    }

    /// <summary><b>Catches:</b> a start that goes on from an answer that came after the suspend (a passed probe is
    /// discarded, ADR-023 decision 3), one that mounts after a quick resume on the strength of a probe sent before
    /// the sleep, and a host that ends mounted twice or not at all when both the start and the resume enable it.</summary>
    /// <param name="survivors">What an earlier run left mounted.</param>
    /// <param name="point">The call the start is in. It ignores being cancelled.</param>
    /// <param name="events">S suspend, R resume, N network change, all while the call is held.</param>
    [Theory]
    [MemberData(nameof(PointsAndSequences))]
    public async Task Power_events_during_any_call_of_the_start_end_as_the_last_one_says(string survivors, string point, string events)
    {
        await using var world = new SupervisorWorld(Hosts, Survivors(survivors));
        var hold = world.Checkpoints.Arm(point, deaf: true);
        _ = world.Start();
        await world.ReachAsync(hold);
        var sentBefore = world.Sent(Happened.MountSent);

        foreach (var e in events)
        {
            _ = Raise(world, e);
        }

        var raised = world.Tape.Count;
        hold.Release();
        await world.QuiesceAsync();

        if (events == "S")
        {
            Assert.True(world.Sent(Happened.MountSent) == sentBefore, world.Explain($"a mount was sent after the suspend ({raised})"));
        }

        await AssertEndsMountedOnceAsync(world, adopted: survivors == "own drives");
    }

    /// <summary><b>Catches:</b> a probe the suspend cut that is counted as an answer: the user is told that a mount
    /// failed, or that a host cannot be reached, because the lid was closed (ADR-012 amendment 3, item 2).</summary>
    /// <param name="point">The probe. It gives up when it is cancelled.</param>
    [Theory]
    [InlineData("shallow:nas")]
    [InlineData("deep:nas")]
    [InlineData("shallow:media")]
    [InlineData("deep:media")]
    [InlineData("shallow:scratch")]
    [InlineData("deep:archive")]
    public async Task A_probe_the_suspend_cut_is_no_failure(string point)
    {
        await using var world = new SupervisorWorld(Hosts);
        var hold = world.Checkpoints.Arm(point);
        _ = world.Start();
        await world.ReachAsync(hold);

        await world.QuiesceAsync(world.Suspend());

        foreach (var host in world.Supervisor.GetSnapshot())
        {
            // The on-demand host rests in Ready if its own probe had passed; a suspend takes down drives, not hosts.
            var probed = host.HostKey == "scratch" && point == "deep:archive";
            Assert.True(host.State == (probed ? MountState.Ready : MountState.Disabled), world.Explain($"{host.HostKey} is {host.State}"));
            Assert.True(
                host.ConsecutiveMountFailures == 0 && !world.DrainCauses(host.HostKey).Contains(DrainCause.MountFailure),
                world.Explain($"{host.HostKey} is said to have failed to mount"));
        }

        await AssertEndsMountedOnceAsync(world, adopted: false);
    }

    /// <summary><b>Catches:</b> a resume, or a second suspend, that arrives while the first suspend's unmounts are
    /// still with rclone and finds the hosts neither mounted nor Disabled: lost, or mounted twice.</summary>
    [Theory]
    [InlineData("R")]
    [InlineData("RS")]
    [InlineData("RSR")]
    [InlineData("SR")]
    [InlineData("NR")]
    [InlineData("RNN")]
    public async Task Power_events_during_the_unmounts_of_a_suspend_that_cut_the_start_end_as_the_last_one_says(string events)
    {
        await using var world = new SupervisorWorld(Hosts, Survivors("own drives"));
        var probing = world.Checkpoints.Arm("shallow:archive");
        _ = world.Start();
        await world.ReachAsync(probing);
        var unmounting = world.Checkpoints.Arm("unmount:Q:", deaf: true);

        // Cuts the start's probe, which nobody releases; media was mounted by this start, nas and scratch adopted.
        _ = world.Suspend();
        await world.ReachAsync(unmounting);
        foreach (var e in events)
        {
            _ = Raise(world, e);
        }

        unmounting.Release();
        await world.QuiesceAsync();
        await AssertEndsMountedOnceAsync(world, adopted: true);
    }

    /// <summary><b>Catches:</b> a host whose drive rclone would not let go of at the suspend, and which the resume
    /// therefore found still draining: mounted over the old mount, mounted twice, or never again.</summary>
    [Theory]
    [InlineData("shallow:archive")]
    [InlineData("deep:archive")]
    public async Task A_drive_that_only_goes_after_the_resume_is_mounted_again_once(string point)
    {
        await using var world = new SupervisorWorld(Hosts);
        var hold = world.Checkpoints.Arm(point);
        _ = world.Start();
        await world.ReachAsync(hold);
        world.Rclone.Stick("P:");
        await world.QuiesceAsync(world.Suspend());
        Assert.Equal(MountState.Draining, world.State("nas"));
        Assert.Equal("P: nas", world.Up);

        await world.QuiesceAsync(world.Resume());
        Assert.Equal(1, world.Sent(Happened.MountSent, "nas"));
        Assert.Equal(MountState.Mounted, world.State("media"));

        await world.PassAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(1, world.Sent(Happened.MountSent, "nas"));
        world.Rclone.UnstickAll();
        await world.PassAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(2, world.Sent(Happened.MountSent, "nas"));
        world.AssertAtRest();
        await world.AssertQuietForTenMinutesAsync();
    }

    /// <summary>Handles the end of every test here: asleep, nothing is up and nothing comes up by itself; awake,
    /// everything is up, and since the last wake each host was mounted once.</summary>
    /// <param name="world">The world.</param>
    /// <param name="adopted">Whether the on-demand drive was up when the start found it, so that it must be up
    /// again; null when the test does not claim either.</param>
    private static async Task AssertEndsMountedOnceAsync(SupervisorWorld world, bool? adopted)
    {
        world.AssertRules();
        if (world.Asleep)
        {
            Assert.Equal("", world.Up);
            var sent = world.Sent(Happened.MountSent);
            await world.PassAsync(TimeSpan.FromMinutes(6));
            world.AssertRules();
            Assert.Equal(sent, world.Sent(Happened.MountSent));
            await world.QuiesceAsync(world.Resume());
        }

        // No clock advance: a resume waits for no ladder.
        world.AssertAtRest();
        const string persistent = "P: nas, Q: media, R: archive";
        const string all = persistent + ", S: scratch";
        Assert.True(
            adopted is null ? world.Up is persistent or all : world.Up == (adopted == true ? all : persistent),
            world.Explain($"expected {(adopted == true ? all : persistent)}"));
        var wake = world.Tape.Of(Happened.Resume).LastOrDefault()?.Index ?? 0;
        foreach (var key in new[] { "nas", "media", "archive" })
        {
            Assert.True(world.Sent(Happened.MountSent, key, wake) <= 1, world.Explain($"{key} was mounted more than once since the wake ({wake})"));
        }

        await world.AssertQuietForTenMinutesAsync();
    }

    private static Task Raise(SupervisorWorld world, char e) => e switch
    {
        'T' => world.Start(),
        'S' => world.Suspend(),
        'R' => world.Resume(),
        'N' => world.Supervisor.NetworkChangedAsync(),
        _ => throw new ArgumentOutOfRangeException(nameof(e)),
    };
}
