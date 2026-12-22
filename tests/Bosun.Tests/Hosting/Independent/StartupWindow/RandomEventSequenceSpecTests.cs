using System.Text;
using Bosun.Configuration;

namespace Bosun.Tests.Hosting.Independent.StartupWindow;

/// <summary>
/// bs-k4yc, all four requirements at once: random configurations, random hold points and random events,
/// from fixed seeds. The safety rules are checked over the whole tape and the end state against the model
/// in <see cref="StartupWorld.AssertMatchesLatestInputs"/>, first as the events left it, then after the
/// machine is woken and rclone has recovered, then after a shutdown.
/// </summary>
/// <remarks>
/// A failure prints the seed and the script. Everything the script does is decided before the start is
/// released from the hold it is at, while the supervisor can do nothing, so a seed replays exactly.
/// </remarks>
public sealed class RandomEventSequenceSpecTests
{
    private static readonly string[] Keys = ["nas", "media", "archive", "scratch", "lab", "spare"];
    private static readonly string[] Letters = ["P:", "Q:", "R:", "S:", "T:", "U:", "V:", "W:"];

    public static TheoryData<int> Seeds
    {
        get
        {
            var data = new TheoryData<int>();
            for (var seed = 1; seed <= 120; seed++)
            {
                data.Add(seed);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task A_random_sequence_ends_where_the_latest_inputs_say(int seed)
    {
        var random = new Random(seed);
        var script = new StringBuilder($"seed {seed}:");
        var hosts = RandomHosts(random);
        await using var world = new StartupWorld(hosts);
        try
        {
            await RunAsync(world, random, script);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{script}{Environment.NewLine}{ex.Message}", ex);
        }
    }

    private static async Task RunAsync(StartupWorld world, Random random, StringBuilder script)
    {
        script.Append($" hosts [{string.Join(", ", world.Hosts.Select(Describe))}]");
        foreach (var host in world.Hosts.Where(_ => random.Next(6) == 0))
        {
            script.Append($" {host.Key}-is-dark");
            world.Probe.SetReachable(host.Hostname, false);
        }

        var launches = random.Next(4) != 0;
        script.Append(launches ? "" : " rclone-fails-to-launch");
        world.Rclone.Launches = launches ? RcdLaunch.Succeed : RcdLaunch.Fail;

        // The start works from the config it was given; an edit saved meanwhile is applied behind it (bs-2yxh).
        var given = world.Hosts;
        var holds = PlanHolds(world, random, launches).Select(world.Checkpoints.Arm).ToList();
        script.Append($" | holds planned [{string.Join(", ", holds.Select(h => h.Point))}]");
        world.BeginStart();

        var rounds = launches ? 1 : 0;
        for (var i = 0; i < holds.Count; i++)
        {
            await world.ReachAsync(holds[i]);
            script.Append($" | at {holds[i].Point}:");

            var suspended = false;
            for (var n = random.Next(1, 7); n > 0; n--)
            {
                var (name, provisions, act) = PickEvent(world, random, rounds > 0);
                script.Append(' ').Append(name);
                await act();
                await world.Orchestrator.WhenRcloneReconciledAsync().WaitAsync(StartupWorld.Guard);
                rounds += provisions;
                suspended |= name == "suspend";

                // Once a suspend has cancelled the probe the start is held in, nothing holds the supervisor any
                // more: it finishes the start, drains, and runs the commands behind it while the next event is
                // raised. Each event is raised against a supervisor that has settled, as it was when the start
                // stayed held until released, so a mount the tape lists after a suspend can only be a real one.
                if (suspended && IsPreemptedBySuspend(holds[i].Point))
                {
                    // The start will not reach its later holds, but a resume that follows enables the hosts again
                    // on its own and would walk into them: nothing is left to wait for there.
                    foreach (var later in holds.Skip(i + 1).ToList())
                    {
                        world.Checkpoints.Disarm(later);
                        holds.Remove(later);
                    }

                    await world.Start.WaitAsync(StartupWorld.Guard);
                    await world.QuiesceAsync();
                }

                // A suspend cancels the probe the start is held in (bs-v3ka: the shallow probe of a host and the
                // deep probe before a mount), so the start finishes without the hold being released, and what it
                // had mounted is down at once. The other calls (the listing of mounts, a mount/mount in flight) are
                // not cancelled and keep it waiting.
                var cut = suspended && IsPreemptedBySuspend(holds[i].Point);
                Assert.True(
                    world.Start.IsCompleted == cut,
                    world.Explain($"the start {(cut ? "is still running" : "finished")} while held at {holds[i].Point}"));
                Assert.True(!cut || !world.Asleep || world.DrivesUp().Count == 0, world.Explain("a drive is up while suspended"));
                world.AssertUserIsTold(world.Rclone.Alive);
            }

            // Once a suspend has arrived the start begins no further host. Rule 1a refuses a host before its
            // deep probe, and again before its mount/mount, while no remote is known to match the definition
            // the start was given: rclone is not healthy, or an edit has removed the host or moved it to
            // another machine. Those holds would never be entered. Only an event at a hold can change either,
            // so what is unreachable here stays so until the next hold.
            foreach (var later in holds.Skip(i + 1).ToList())
            {
                if (suspended || (NeedsTheRemote(later.Point) && !(world.Rclone.Alive && IsWhereItWas(later.Point, given, world.Hosts))))
                {
                    world.Checkpoints.Disarm(later);
                    holds.Remove(later);
                }
            }

            holds[i].Release();
        }

        await world.Start.WaitAsync(StartupWorld.Guard);
        await world.QuiesceAsync();
        world.AssertSafety();
        AssertRounds(world, rounds);

        await world.SettleAsync();
        world.AssertMatchesLatestInputs();

        script.Append(" | wake and recover");
        if (world.Asleep)
        {
            world.Resume();
        }

        if (!world.Rclone.Alive)
        {
            await world.RetryRcloneAsync();
            rounds++;
        }

        await world.SettleAsync();
        world.AssertMatchesLatestInputs();
        AssertRounds(world, rounds);

        script.Append(" | shutdown");
        await world.StopAsync();
        Assert.Empty(world.DrivesUp());
        Assert.False(world.Events.HasSubscribers);
    }

    /// <summary>One round of provisioning for each rcd that came up and for each edit, no more and no fewer.
    /// Only a host that was there from the start and never left is in every round.</summary>
    private static void AssertRounds(StartupWorld world, int rounds)
    {
        const string always = "anchor";
        Assert.True(
            world.Provisions(always) == rounds,
            world.Explain($"{world.Provisions(always)} rounds of provisioning, expected {rounds}"));
    }

    private static bool IsPreemptedBySuspend(string point) => point.Split(':')[0] is "shallow" or "deep";

    private static bool NeedsTheRemote(string point) => point.Split(':')[0] is "deep" or "mount";

    /// <summary>The host of <paramref name="point"/> is still configured, at the machine the start was given.
    /// A new letter, folder or tier leaves its remote as it is, so the start still reaches the point.</summary>
    private static bool IsWhereItWas(string point, IReadOnlyList<HostSpec> given, IReadOnlyList<HostSpec> now)
    {
        var key = point.Split(':')[1];
        return now.SingleOrDefault(h => h.Key == key)?.Hostname == given.Single(h => h.Key == key).Hostname;
    }

    /// <summary>One to three points the start is certain to reach, in the order it reaches them.</summary>
    private static List<string> PlanHolds(StartupWorld world, Random random, bool rcloneUp)
    {
        var reached = new List<string> { "list" };
        foreach (var host in world.Hosts.Where(h => h.Mode != MountMode.None))
        {
            reached.Add($"shallow:{host.Key}");
            if (rcloneUp && host.Mode == MountMode.Persistent && world.Probe.Answers(host.Hostname))
            {
                reached.Add($"deep:{host.Key}");
                reached.Add($"mount:{host.Key}");
            }
        }

        return Enumerable.Range(0, reached.Count)
            .OrderBy(_ => random.Next())
            .Take(random.Next(1, 4))
            .Order()
            .Select(i => reached[i])
            .ToList();
    }

    /// <returns>The event, and how many rounds of provisioning it calls for.</returns>
    private static (string Name, int Provisions, Func<Task> Act) PickEvent(StartupWorld world, Random random, bool everProvisioned)
    {
        while (true)
        {
            switch (random.Next(16))
            {
                case 0 or 1 or 2:
                    return ("suspend", 0, world.SuspendAsync);
                case 3 or 4 when world.Asleep || random.Next(4) == 0:
                    return ("resume", 0, () => Now(world.Resume));
                case 5:
                    return ("network", 0, () => Now(world.Events.RaiseNetworkAddressChanged));
                case 6 when world.Asleep:
                    return ("night", 0, () => Now(() => world.SupervisorTime.Advance(TimeSpan.FromHours(8))));
                case 7 when world.Rclone.Alive:
                    return ("crash", 0, world.CrashRcloneAsync);
                case 7:
                    return ("retry", 1, () => world.RetryRcloneAsync());
                case 8 when random.Next(2) == 0:
                    return ("restart", 1, () => world.RestartRcloneAsync());
                case 8:
                    return ("failed-restart", 0, () => world.RestartRcloneAsync(RcdLaunch.Fail));
                case 9 or 10 or 11:
                    var (name, hosts) = Edit(world.Hosts, random);

                    // Until rclone has once been healthy there is nothing to rewrite; its recovery will.
                    return (name, everProvisioned ? 1 : 0, () => Now(() => world.Publish(hosts)));
                case 12:
                    // Up to three, so that the ladder (5, 15, 30 s) is over long before the world has settled.
                    var refused = world.Hosts[random.Next(world.Hosts.Count)].Key;
                    var times = random.Next(1, 4);
                    return ($"refuse({refused} x{times})", 0, () => Now(() => world.Rclone.RefuseMounts(refused, times)));
                case 13 when world.DrivesUp().Count > 0:
                    var drive = world.DrivesUp()[random.Next(world.DrivesUp().Count)];
                    HostSpec? instead = random.Next(3) == 0 ? null : HostSpec.Persistent("stranger", drive);
                    return ($"{(instead is null ? "lose" : "wrong-remote")}({drive})", 0, () => Now(() => world.Rclone.Replace(drive, instead)));
                case 14:
                    return ("unmount-all", 0, () => Now(() => Repair(world, CancellationToken.None)));
                case 15:
                    return ("unmount-all-given-up", 0, () => Now(() => Repair(world, new CancellationToken(canceled: true))));
            }
        }
    }

    /// <summary>"Unmount all and re-probe", behind the start. During a sleep it is refused, which is an answer.</summary>
    private static void Repair(StartupWorld world, CancellationToken caller) => _ = world.Supervisor.RepairAllAsync(caller)
        .ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    private static HostSpec[] RandomHosts(Random random)
    {
        var keys = Keys.OrderBy(_ => random.Next()).Take(random.Next(1, 5)).ToList();
        var hosts = new List<HostSpec>();
        foreach (var key in keys)
        {
            hosts.Add(RandomHost(key, hosts, random));
        }

        // Never edited, so its remote is written in every round. Persistent, so there is always a mount.
        hosts.Insert(random.Next(hosts.Count + 1), HostSpec.Persistent("anchor", "M:"));
        return [.. hosts];
    }

    private static HostSpec RandomHost(string key, IEnumerable<HostSpec> others, Random random) => random.Next(6) switch
    {
        0 => HostSpec.TerminalOnly(key),
        1 => HostSpec.OnDemand(key, FreeLetter(others, random)),
        _ => HostSpec.Persistent(key, FreeLetter(others, random)),
    };

    /// <summary>A letter nobody has now. Somebody may have had it one edit ago, and still be draining it.</summary>
    private static string FreeLetter(IEnumerable<HostSpec> hosts, Random random)
    {
        var free = Letters.Except(hosts.Select(h => h.Drive ?? ""), StringComparer.OrdinalIgnoreCase).ToList();
        return free[random.Next(free.Count)];
    }

    private static (string Name, HostSpec[] Hosts) Edit(IReadOnlyList<HostSpec> now, Random random)
    {
        while (true)
        {
            var editable = now.Where(h => h.Key != "anchor").ToList();
            var absent = Keys.Except(now.Select(h => h.Key), StringComparer.Ordinal).ToList();
            var kind = random.Next(6);
            if (kind == 0 && absent.Count > 0)
            {
                var added = RandomHost(absent[random.Next(absent.Count)], now, random);
                return ($"add({Describe(added)})", [.. now, added]);
            }

            if (kind == 0 || editable.Count == 0)
            {
                continue;
            }

            var host = editable[random.Next(editable.Count)];
            if (kind == 1)
            {
                return ($"remove({host.Key})", [.. now.Where(h => h != host)]);
            }

            var changed = kind switch
            {
                2 => host with { Site = host.Site == "a" ? "b" : "a" },
                3 when host.Drive is not null => host with { Drive = FreeLetter(now, random) },
                4 when host.Drive is not null => host with { RemotePath = host.RemotePath + "/deeper" },
                5 => RandomHost(host.Key, now.Where(h => h != host), random),
                _ => null,
            };
            if (changed is not null && changed != host)
            {
                return ($"edit({Describe(changed)})", [.. now.Select(h => h == host ? changed : h)]);
            }
        }
    }

    private static string Describe(HostSpec host) =>
        host.Mode == MountMode.None ? $"{host.Key} none" : $"{host.Key} {host.Mode} {host.Drive} {host.Hostname}{host.RemotePath}";

    private static Task Now(Action act)
    {
        act();
        return Task.CompletedTask;
    }
}
