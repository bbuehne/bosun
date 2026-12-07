using Bosun.Configuration;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Independent.SuspendPreempt;
using static Bosun.Tests.Supervisor.Independent.SuspendBaselineAndRepairStop.BaselineSpec;

namespace Bosun.Tests.Supervisor.Independent.AdoptionSamplePreemption;

/// <summary>
/// Shared setup for the bs-5ga.4 tests in this folder, written from ADR-023's amendment of 2026-12-06
/// ("startup adoption's sample is preempted the same way"), the bs-5ga.3 amendment it points to, and
/// docs/ARCHITECTURE.md §4 rule 5 ("A mount already under way when the suspend arrives"), rule 7 ("An adopted
/// mount"), rule 9a and §6 ("Bosun crashes with mounts up"), not from the implementation.
/// </summary>
/// <remarks>
/// <para>
/// <b>How adoption is staged.</b> The in-memory rclone table is seeded, before <c>StartAsync</c>, with a mount at
/// the host's drive serving <c>bosun-&lt;key&gt;:&lt;remote_path&gt;</c> (rule 7, "An adopted mount": the only
/// <c>fs</c> adoption accepts). Startup's <c>mount/listmounts</c> then finds it and adopts it, with no
/// <c>mount/mount</c>.
/// </para>
/// <para>
/// <b>How the suspend arrives during startup.</b> Startup runs on the supervisor's channel. A hold captures the
/// adoption sample's <c>vfs/list</c> or <c>vfs/stats</c>; the pump runs until it awaits that call; the test then
/// calls <c>SuspendAsync</c> on its own thread, which queues the suspend behind startup (the amendment's "the
/// suspend, queued behind startup"). <see cref="PreemptSpecHarness.FinishAsync"/>'s guard turns "the suspend
/// waited for the hung call", which nothing else releases, into a failure with a message.
/// </para>
/// <para>
/// Fakes and a fake clock only: no real rclone, drive letter, host, WinFsp, fragment path or wt.exe.
/// </para>
/// </remarks>
internal static class AdoptionSampleSpec
{
    /// <summary>A harness whose rclone table already holds, for each of <paramref name="adopted"/> in order, a
    /// mount at its drive serving its own remote: what a crashed Bosun leaves behind. <paramref name="others"/>
    /// are configured but have nothing mounted.</summary>
    public static PreemptSpecHarness WithSurvivingMounts(HostConfig[] adopted, params HostConfig[] others)
    {
        var h = NewHarness([.. adopted, .. others]);
        foreach (var host in adopted)
        {
            h.Rclone.SeedMount(host.Mount.Drive!, FsOf(host.Key));
        }

        return h;
    }

    /// <summary>
    /// Asserts <paramref name="hostKey"/> was adopted at startup: it went <c>Disabled -&gt; Mounted</c> without
    /// passing through <c>Mounting</c>, and no <c>mount/mount</c> was sent for <paramref name="drive"/>.
    /// A precondition, so that a test about the ADOPTION sample cannot pass on some other mount's sample.
    /// </summary>
    public static void AssertAdopted(PreemptSpecHarness h, string hostKey, string drive)
    {
        var transitions = h.Transitions(hostKey);
        Assert.True(
            transitions.Count > 0 && transitions[0].From == MountState.Disabled && transitions[0].To == MountState.Mounted,
            $"setup: {hostKey} was not adopted at startup (first transition should be Disabled -> Mounted):{Environment.NewLine}{Dump(h, hostKey)}");
        Assert.True(h.MountCalls(drive) == 0, $"setup: a mount/mount was sent for {drive}, so this is not an adoption");
    }

    /// <summary>
    /// Starts the supervisor with the adoption sample's <paramref name="operation"/> call ("vfslist" or
    /// "vfsstats") held, calls <c>SuspendAsync</c> while it is in flight, and finishes. Returns the startup task
    /// (completed, outcome not yet inspected), the hold, and the log position at the suspend's arrival.
    /// </summary>
    public static async Task<(Task Start, Hold Hold, int LogMark)> StartWithSuspendDuringAdoptionSampleAsync(
        PreemptSpecHarness h, string operation, OnCancel onCancel = OnCancel.LikeProduction, string? fs = null)
    {
        var hold = fs is null ? h.HRclone.HoldNext(onCancel, operation) : h.HRclone.HoldNextAt(onCancel, operation, fs);
        var start = h.Supervisor.StartAsync();
        var pump = h.StartPump();
        await PreemptSpecHarness.ArrivedAsync(hold, $"the adoption sample's {operation} call");
        var mark = h.Logger.Entries.Count;

        var suspend = SuspendCaller.Call(h.Supervisor);
        AssertSuspendCancelled(hold, $"the in-flight adoption-sample {operation} call");

        if (onCancel == OnCancel.Ignore)
        {
            // The call returns a real answer, but only after its token was cancelled (ADR-023 decision 3:
            // decided by the token, never by the outcome).
            await PreemptSpecHarness.WaitForAsync(() => hold.TokenCancelled, "the held adoption sample's token was never cancelled");
            hold.Release();
        }

        await h.FinishAsync(pump, $"the suspend waited for the adoption sample's hung {operation} call", suspend, start);
        await suspend;
        return (start, hold, mark);
    }
}
