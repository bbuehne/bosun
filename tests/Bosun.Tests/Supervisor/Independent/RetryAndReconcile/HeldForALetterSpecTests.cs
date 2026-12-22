using Bosun.Configuration;
using Bosun.Supervisor;
using Bosun.Tests.Hosting.Independent.StartupWindow;
using static Bosun.Tests.Hosting.Independent.StartupWindow.HostSpec;

namespace Bosun.Tests.Supervisor.Independent.RetryAndReconcile;

/// <summary>
/// bs-nhvs: a persistent host that is refused its mount because another host is still unmounting that letter.
/// It waits in <c>Ready</c> for the letter; nothing else will wake it, so every event that changes what it waits
/// for has to be noticed.
/// </summary>
public sealed class HeldForALetterSpecTests
{
    /// <summary>nas moves from P: to T: and rclone does not let go of P:; media has been given P: and waits.</summary>
    private static async Task<SupervisorWorld> HeldAsync()
    {
        var world = new SupervisorWorld([Persistent("nas", "P:"), Persistent("media", "Q:")]);
        await world.StartedAsync();
        world.Rclone.Stick("P:");
        await world.QuiesceAsync(world.Edit(Persistent("nas", "T:"), Persistent("media", "P:")));
        Assert.Equal(MountState.Draining, world.State("nas"));
        Assert.Equal(MountState.Ready, world.State("media"));
        Assert.Equal("P: nas", world.Up);
        return world;
    }

    /// <summary><b>Catches:</b> a host left in Ready for ever because the letter it waited for is no longer the one
    /// it has; one that takes a letter which still shows the other host's files; one that forgets it was waiting
    /// after an edit, a network change or a sleep; and one mounted after it was switched off.</summary>
    /// <param name="events">What happens to media while it waits, each fully handled. U and P its letter, F a new
    /// folder, 0 mode none, D on-demand, 1 persistent again, X removed, N network change, S suspend, R resume.</param>
    /// <param name="meanwhile">media's drive before P: is free.</param>
    /// <param name="finally">All drives once it is.</param>
    [Theory]
    [InlineData("", null, "P: media, T: nas")]
    [InlineData("U", "U:", "T: nas, U: media")]
    [InlineData("F", null, "P: media, T: nas")]
    [InlineData("FU", "U:", "T: nas, U: media")]
    [InlineData("UP", null, "P: media, T: nas")]
    [InlineData("N", null, "P: media, T: nas")]
    [InlineData("NNU", "U:", "T: nas, U: media")]
    [InlineData("0", null, "T: nas")]
    [InlineData("01", null, "P: media, T: nas")]
    [InlineData("0U1", "U:", "T: nas, U: media")]
    [InlineData("D", null, "T: nas")]
    [InlineData("DU", null, "T: nas")]
    [InlineData("D1", null, "P: media, T: nas")]
    [InlineData("X", null, "T: nas")]
    [InlineData("XA", null, "P: media, T: nas")]
    [InlineData("SR", null, "P: media, T: nas")]
    [InlineData("SUR", "U:", "T: nas, U: media")]
    [InlineData("USR", "U:", "T: nas, U: media")]
    public async Task A_host_waiting_for_a_letter_is_mounted_as_soon_as_its_letter_is_free(string events, string? meanwhile, string @finally)
    {
        await using var world = await HeldAsync();
        foreach (var e in events)
        {
            await world.QuiesceAsync(Raise(world, e));
        }

        world.AssertRules();
        var expected = meanwhile is null ? "P: nas" : $"P: nas, {meanwhile} media";
        Assert.True(world.Up == expected, world.Explain($"expected {expected} while P: is stuck"));

        world.Rclone.UnstickAll();
        await world.PassAsync(TimeSpan.FromSeconds(5));

        Assert.True(world.Up == @finally, world.Explain($"expected {@finally}"));
        world.AssertAtRest();
        if (events == "D")
        {
            // The idle probe that was armed while media was persistent still comes, once. Not claimed either way.
            await world.PassAsync(TimeSpan.FromMinutes(1));
        }

        await world.AssertQuietForTenMinutesAsync();
    }

    private static Task Raise(SupervisorWorld world, char e) => e switch
    {
        'S' => world.Suspend(),
        'R' => world.Resume(),
        'N' => world.Supervisor.NetworkChangedAsync(),
        'U' or 'P' => world.Edit("media", h => h! with { Drive = e + ":" }),
        'F' => world.Edit("media", h => h! with { RemotePath = h.RemotePath + "/deeper" }),
        '0' => world.Edit("media", h => h! with { Mode = MountMode.None }),
        'D' => world.Edit("media", h => h! with { Mode = MountMode.OnDemand }),
        '1' => world.Edit("media", h => h! with { Mode = MountMode.Persistent }),
        'X' => world.Edit("media", _ => null),
        'A' => world.Edit("media", _ => Persistent("media", "P:")),
        _ => throw new ArgumentOutOfRangeException(nameof(e)),
    };
}
