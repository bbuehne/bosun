using Bosun.Configuration;
using static Bosun.Tests.Hosting.Independent.RemoteProvisioning.Machine;

namespace Bosun.Tests.Hosting.Independent.RemoteProvisioning;

/// <summary>
/// bs-dh6n, R1 to R7 at once: random edits, late writes, timeouts, refusals, crashes, restarts, suspends and
/// resumes from fixed seeds. After every step no drive may have shown the wrong machine and nothing may repeat
/// without a wait; after everything is mended, and with nobody touching anything, everything is the newest; and
/// then an hour passes in which nothing is asked of rclone beyond its routine checks.
/// </summary>
/// <remarks>A failure prints the seed and everything that happened. The steps of a seed are always the same; which
/// of two threads got somewhere first within a step can differ, and no assertion depends on it.</remarks>
[Collection(RemoteProvisioningCollection.Name)]
public sealed class RandomProvisioningSequenceSpecTests
{
    private static readonly string[] Keys = ["nas", "media", "archive"];

    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 150)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task In_any_order_no_drive_shows_the_wrong_machine_and_everything_ends_as_the_newest(int seed)
    {
        var random = new Random(seed);
        await using var world = new RemoteWorld(Persistent("nas", "P:"), Persistent("media", "Q:"), OnDemand("archive", "R:"));
        world.Rcd.Say($"seed {seed}");
        if (random.Next(3) == 0)
        {
            world.Rcd.WriteFile("nas", Persistent("nas", "P:", "z").At);
        }

        world.Rcd.LaunchFails = random.Next(5) == 0;
        await world.StartedAsync();
        for (var step = 0; step < 30; step++)
        {
            var before = Counts(world);
            var seconds = await StepAsync(world, random);
            await world.QuietAsync();
            world.AssertSafe();
            AssertBounded(world, before, seconds);
        }

        await world.MendEverythingAsync();
        world.AssertEverythingIsTheNewest();

        var settled = Counts(world);
        await world.AdvanceAsync(TimeSpan.FromHours(1), TimeSpan.FromSeconds(30));
        Assert.True(settled.SequenceEqual(Counts(world)), world.Explain("something is still being done with nothing to do"));
        world.AssertEverythingIsTheNewest();
    }

    private static List<(string Call, int Count)> Counts(RemoteWorld world) =>
        [.. from key in Keys
            from call in new[] { "get", "create", "deep", "mount" }
            select ($"{call}:{key}", world.Rcd.Count($"{call}:{key}"))];

    /// <summary>R6: a step that takes no time allows a handful of calls for each host, and each five seconds that
    /// pass allow one more. A loop without a wait is thousands.</summary>
    private static void AssertBounded(RemoteWorld world, List<(string Call, int Count)> before, int seconds)
    {
        foreach (var ((call, was), (_, now)) in before.Zip(Counts(world)))
        {
            Assert.True(now - was <= 6 + (seconds / 5), world.Explain($"{call}: {now - was} calls in one step of {seconds} s"));
        }
    }

    /// <returns>How many seconds the step let pass, at most.</returns>
    private static async Task<int> StepAsync(RemoteWorld world, Random random)
    {
        var key = Keys[random.Next(3)];
        switch (random.Next(20))
        {
            case 0 or 1 or 2:
                var site = "abc"[random.Next(3)].ToString();
                world.Edit(key, m => m.MovedTo(site));
                return 0;
            case 3:
                world.Edit(key, m => m with { At = m.At with { Port = m.At.Port == 22 ? 2222 : 22 } });
                return 0;
            case 4:
                world.Edit(key, m => m with { At = m.At with { User = m.At.User + "x" } });
                return 0;
            case 5 when world.Machines.Any(m => m.Key == key):
                world.Publish([.. world.Machines.Where(m => m.Key != key)]);
                return 0;
            case 5:
                world.Publish([.. world.Machines, key == "archive" ? OnDemand(key, "R:", "b") : Persistent(key, key == "nas" ? "P:" : "Q:", "b")]);
                return 0;
            case 6 or 7 or 8:
                var point = new[] { "", "", "answer:" }[random.Next(3)] + new[] { "get:", "create:", "create:" }[random.Next(3)] + key;
                world.Rcd.Say($"hold the next {point}");
                world.Gates.Arm(point);
                return 0;
            case 9 or 10 when world.Gates.Held.Count > 0:
                var held = world.Gates.Held[random.Next(world.Gates.Held.Count)];
                world.Rcd.Say($"release {held.Point}");
                held.Release();
                return 0;
            case 11:
                world.Rcd.Say($"hold the next deep:{key}");
                world.Gates.Arm($"deep:{key}");
                return 0;
            case 12 or 13:
                var seconds = new[] { 1, 6, 11, 31, 65 }[random.Next(5)];
                world.Rcd.Say($"{seconds} s pass");
                await world.AdvanceAsync(TimeSpan.FromSeconds(seconds));
                return seconds;
            case 14 when random.Next(2) == 0:
                world.Rcd.Say($"rcd refuses {key}");
                world.Rcd.Reject(key, "scripted refusal");
                return 0;
            case 14:
                world.Rcd.Say("rcd refuses nothing");
                world.Rcd.AcceptAll();
                return 0;
            case 15 when world.Rcd.Alive:
                await world.CrashRcloneAsync();
                return 0;
            case 15 or 16:
                world.Rcd.LaunchFails = random.Next(3) == 0;
                await world.RestartRcloneAsync();
                return 0;
            case 17 when world.Asleep:
                await world.ResumeAsync();
                return 0;
            case 17:
                await world.SuspendAsync();
                return 10;
            case 18 when random.Next(2) == 0:
                world.Rcd.Say("network change");
                world.Events.RaiseNetworkAddressChanged();
                return 0;
            case 18:
                world.Fragment.Fail("scripted");
                return 0;
            case 19 when world.Machines.Any(m => m.Key == "archive"):
                // The user's click. Refusing it is an answer; mounting the wrong machine is not. Not awaited: a held
                // probe can be ahead of it.
                world.Rcd.Say("click archive");
                _ = world.Supervisor.RequestMountAsync("archive").ContinueWith(
                    t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                return 0;
            default:
                return 0;
        }
    }
}
