using Bosun.Supervisor;
using Bosun.Tests.Hosting.Independent.StartupWindow;
using static Bosun.Tests.Hosting.Independent.StartupWindow.HostSpec;

namespace Bosun.Tests.Supervisor.Independent.RetryAndReconcile;

/// <summary>ARCHITECTURE section 4, "a failed mount is never retried immediately": an enable that was already
/// queued (a retry timer that had fired, the re-enable a drain queues) must not retry a mount that something
/// else has tried, and failed, in the meantime.</summary>
public sealed class StaleEnableSpecTests
{
    [Theory]
    [InlineData("Nt", 1)]
    [InlineData("tN", 2)]
    [InlineData("Et", 1)]
    [InlineData("SRt", 1)]
    [InlineData("StR", 1)]
    [InlineData("NtN", 2)]
    public async Task A_fired_timer_does_not_retry_what_has_just_failed(string order, int attempts)
    {
        await using var world = new SupervisorWorld([Persistent("nas", "P:"), Persistent("media", "Q:")]);
        world.Rclone.RefuseMounts("nas", int.MaxValue);
        await world.StartedAsync();
        var release = world.Block();
        foreach (var e in order)
        {
            _ = e switch
            {
                'N' => world.Supervisor.NetworkChangedAsync(),
                'S' => world.Suspend(),
                'R' => world.Resume(),
                'E' => world.Edit("nas", h => h! with { RemotePath = "/srv/other" }),
                _ => Fire(world),
            };
        }

        release.SetResult();
        await world.QuiesceAsync();
        world.AssertRules();
        Assert.True(world.Sent(Happened.MountSent, "nas") == 1 + attempts, world.Explain($"expected {attempts} attempts with no time passing"));
    }

    /// <summary>The events are queued while media's unmount is in flight. media's own re-enable is queued behind
    /// them, so it is out of date once they have tried media. nas was unmounted first: its re-enable is queued
    /// ahead of them, runs in its own right, and a network change or an edit may then retry it at once (ADR-012
    /// Amendment 3 item 4(c)), so two attempts are correct there.</summary>
    [Theory]
    [InlineData("media", "N", 1)]
    [InlineData("media", "E", 1)]
    [InlineData("media", "SR", 1)]
    [InlineData("nas", "N", 2)]
    [InlineData("nas", "E", 2)]
    [InlineData("nas", "SR", 1)]
    public async Task The_re_enable_of_a_repair_does_not_retry_what_has_just_failed(string host, string order, int attempts)
    {
        await using var world = new SupervisorWorld([Persistent("nas", "P:"), Persistent("media", "Q:")]);
        await world.StartedAsync();
        world.Rclone.RefuseMounts(host, int.MaxValue);
        var hold = world.Checkpoints.Arm("unmount:Q:", deaf: true);
        _ = world.Supervisor.RepairAllAsync().ContinueWith(t => t.Exception, TaskScheduler.Default);
        await world.ReachAsync(hold);
        foreach (var e in order)
        {
            _ = e switch
            {
                'N' => world.Supervisor.NetworkChangedAsync(),
                'S' => world.Suspend(),
                'R' => world.Resume(),
                _ => world.Edit(host, h => h! with { RemotePath = "/srv/other" }),
            };
        }

        hold.Release();
        await world.QuiesceAsync();
        world.AssertRules();
        Assert.True(world.Sent(Happened.MountSent, host) == 1 + attempts, world.Explain($"expected {attempts} attempts with no time passing"));
    }

    private static Task Fire(SupervisorWorld world)
    {
        world.Time.Advance(TimeSpan.FromSeconds(5));
        return Task.CompletedTask;
    }
}
