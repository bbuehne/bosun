using Bosun.Tests.Supervisor.Independent.SuspendPreempt;

namespace Bosun.Tests.Supervisor.Independent.SuspendBatchEdgeCases;

/// <summary>
/// Shared observations for the bs-mua.2 tests in this folder: four edge cases of the suspend batch that
/// docs/ARCHITECTURE.md §4 rule 5 and ADR-023 left open, recorded as current behaviour by the maintainer's
/// decision of 2026-12-06 (bd bs-mua.2 notes). Built on the bs-mua.1 harness
/// (<see cref="SuspendSweepAlreadyDraining.AlreadyDrainingSpec"/>, <see cref="PreemptSpecHarness"/>): a fake
/// clock, the in-memory mount table, and <see cref="HoldableRclone"/>, which models rcd's one mount lock
/// (bs-6lu). Nothing here reaches a real drive letter, <c>rclone rcd</c>, WinFsp, <c>SystemEvents</c> or a host.
/// </summary>
internal static class BatchEdgeCaseSpec
{
    /// <summary>Fake-clock times of every <c>mount/unmount</c> at <paramref name="drive"/> recorded since
    /// <paramref name="mark"/>, in arrival order.</summary>
    public static IReadOnlyList<DateTimeOffset> UnmountTimesSince(PreemptSpecHarness h, int mark, string drive) =>
        h.HRclone.Calls.Skip(mark)
            .Where(c => c.Operation == "unmount" && string.Equals(c.Target, drive, StringComparison.OrdinalIgnoreCase))
            .Select(c => c.At)
            .ToList();

    /// <summary>
    /// Moves the fake clock to <paramref name="until"/> in 100 ms steps WITHOUT a second consumer, while the
    /// channel is blocked on a held rc call (<paramref name="pump"/> is the pump stuck on it). After each step,
    /// <paramref name="check"/> runs, so a test can assert that nothing happened before the held call returns.
    /// Fails if the pump finishes early: that would mean the call the test meant to hold was not the one
    /// blocking the channel.
    /// </summary>
    public static void StallUntil(PreemptSpecHarness h, Task pump, DateTimeOffset until, Action check)
    {
        while (h.Now < until)
        {
            var step = until - h.Now < TimeSpan.FromMilliseconds(100) ? until - h.Now : TimeSpan.FromMilliseconds(100);
            h.FireTimers(step);
            Assert.False(pump.IsCompleted, "setup: the channel was released before the held rc call returned");
            check();
        }
    }

    /// <summary>
    /// Catches the next drain-retry step of a host that is already <c>Draining</c> inside its own
    /// <c>mount/unmount</c> (<paramref name="stepCall"/>, armed by the caller), by firing timers in 100 ms steps
    /// and pumping until the pump blocks. Returns the blocked pump. Fails if no step is caught before
    /// <paramref name="latest"/>.
    /// </summary>
    public static async Task<Task> CatchOwnDrainStepAsync(PreemptSpecHarness h, Hold stepCall, DateTimeOffset latest)
    {
        var pump = Task.CompletedTask;
        while (!stepCall.HasArrived)
        {
            Assert.True(h.Now < latest, "setup: the host's own drain step never retried in time");
            h.FireTimers(TimeSpan.FromMilliseconds(100));
            pump = h.StartPump();
            if (!pump.IsCompleted)
            {
                break; // the channel is busy: with the step, confirmed next
            }
        }

        await PreemptSpecHarness.ArrivedAsync(stepCall, "the host's own drain-retry unmount");
        Assert.False(pump.IsCompleted, "setup: the pump is not blocked on the held drain step");
        return pump;
    }

    public static string Offsets(IEnumerable<DateTimeOffset> times, DateTimeOffset origin) =>
        "[" + string.Join(", ", times.Select(t => $"+{(t - origin).TotalSeconds:0.###} s")) + "]";
}
