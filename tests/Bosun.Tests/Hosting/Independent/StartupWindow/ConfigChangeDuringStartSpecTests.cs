using Bosun.Configuration;
using Bosun.Supervisor;

namespace Bosun.Tests.Hosting.Independent.StartupWindow;

/// <summary>
/// bs-k4yc, requirement 3: an edit of hosts.toml that arrives while the supervisor's start is running is
/// applied exactly once. Not tested here, and tracked as bs-dh6n: edits that overtake each other, and an
/// edit that overlaps a round of provisioning.
/// </summary>
public sealed class ConfigChangeDuringStartSpecTests
{
    public static TheoryData<string, string> PointsAndEdits()
    {
        var data = new TheoryData<string, string>();
        foreach (var point in new[] { "list", "shallow:nas", "mount:nas", "shallow:media", "mount:archive" })
        {
            foreach (var edit in Edits.Names)
            {
                data.Add(point, edit);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(PointsAndEdits))]
    public async Task An_edit_is_applied_exactly_once(string point, string edit)
    {
        await using var world = new StartupWorld(Edits.Before);
        var hold = await world.StartHeldAtAsync(point);

        world.Publish(Edits.After(edit));
        await world.FinishStartAsync(hold);
        world.AssertMatchesLatestInputs();

        foreach (var host in world.Hosts)
        {
            var was = Edits.Before.SingleOrDefault(h => h.Key == host.Key);
            var persistent = host.Mode == MountMode.Persistent ? 1 : 0;

            // One round of provisioning by the start, for a host it knew, and one by the edit.
            Assert.Equal(was is null ? 1 : 2, world.Provisions(host.Key));

            if (was is null)
            {
                Assert.Equal(1, Entries(world, host.Key, MountState.Probing));
                Assert.Equal(persistent, world.Tape.Of(Happened.MountSent, host.Key).Count);
            }
            else if (was == host)
            {
                // Not the host that was edited: mounted by the start and never touched again.
                Assert.Equal(persistent, world.Tape.Of(Happened.MountSent, host.Key).Count);
                Assert.Equal(0, Entries(world, host.Key, MountState.Draining));
            }
            else
            {
                // The start may have mounted the old definition; the edit takes that down once, not twice.
                Assert.InRange(Entries(world, host.Key, MountState.Draining), 0, 1);
            }
        }

        foreach (var gone in Edits.Before.Where(b => world.Hosts.All(h => h.Key != b.Key)))
        {
            Assert.InRange(Entries(world, gone.Key, MountState.Draining), 0, 1);
            Assert.InRange(world.Tape.Of(Happened.MountSent, gone.Key).Count, 0, 1);
        }
    }

    [Fact]
    public async Task An_edit_made_while_rclone_is_down_reaches_the_remotes_when_it_recovers()
    {
        // The remote is named after the host's key alone, so a remote left on the old address would mount
        // the wrong machine's files behind a healthy-looking drive.
        await using var world = new StartupWorld(Edits.Before);
        world.Rclone.Launches = RcdLaunch.Fail;
        var hold = await world.StartHeldAtAsync("shallow:media");

        world.Publish(Edits.After("move mounted to another machine"));
        await world.RetryRcloneAsync();
        await world.FinishStartAsync(hold);

        world.AssertMatchesLatestInputs();
        Assert.Equal("nas.b.example.com", world.Rclone.Mounts.Single(m => m.Host == "nas").Hostname);
    }

    private static int Entries(StartupWorld world, string hostKey, MountState into) =>
        world.Supervisor.GetTransitionHistory().Count(t => t.HostKey == hostKey && t.To == into);
}
