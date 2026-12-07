using Bosun.Repair;
using Bosun.Supervisor;
using Bosun.UI.Tray;

namespace Bosun.Tests.Supervisor.Independent.RestartMarkLifetime;

/// <summary>
/// Shared reading of the outcome for the bs-zhj1 spec tests: the <c>Mounted -&gt; Draining</c> entries the real
/// supervisor recorded for one host, oldest first, and whether the tray would toast each one. "Toasts" is
/// <see cref="UnexpectedUnmountDetector.IsUnexpectedUnmount"/> applied to the real history, not a restatement of
/// the cause, so a test fails on what the user would actually see.
/// </summary>
internal static class RestartMarkSupport
{
    /// <summary>The spec's lifetime: 2 minutes after the restart finished (ARCHITECTURE "Tray notifications").</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    /// <summary>The smallest step the supervisor's clock can tell apart.</summary>
    public static readonly TimeSpan OneTick = TimeSpan.FromTicks(1);

    public static List<MountTransitionEntry> DrainsFromMounted(IMountSupervisor supervisor, string hostKey) =>
        supervisor.GetTransitionHistory()
            .Where(e => e.HostKey == hostKey && e.From == MountState.Mounted && e.To == MountState.Draining)
            .Reverse()
            .ToList();

    public static bool Toasts(MountTransitionEntry entry) => UnexpectedUnmountDetector.IsUnexpectedUnmount(entry);

    /// <summary>Asserts the drain is silent and recorded as a repair.</summary>
    public static void AssertSilentRepair(MountTransitionEntry entry, string because)
    {
        Assert.True(entry.DrainCause == DrainCause.Repair,
            $"{because}: expected DrainCause.Repair, got {entry.DrainCause?.ToString() ?? "null"} ({entry.Trigger})");
        Assert.False(Toasts(entry), $"{because}: the tray would toast this drain");
    }

    /// <summary>Asserts the drain is recorded as automatic and toasts.</summary>
    public static void AssertToastingAutomatic(MountTransitionEntry entry, string because)
    {
        Assert.True(entry.DrainCause == DrainCause.Automatic,
            $"{because}: expected DrainCause.Automatic, got {entry.DrainCause?.ToString() ?? "null"} ({entry.Trigger})");
        Assert.True(Toasts(entry), $"{because}: the tray would not toast this drain");
    }
}

/// <summary>Answers every confirmation Yes and records every error shown. No dialog.</summary>
internal sealed class ConfirmingPrompt : IRepairPrompt
{
    public List<(string Title, string Message)> Errors { get; } = [];

    public Task<RepairConfirmation> ConfirmAsync(string title, string message) =>
        Task.FromResult(RepairConfirmation.Confirmed);

    public void ShowError(string title, string message) => Errors.Add((title, message));
}
