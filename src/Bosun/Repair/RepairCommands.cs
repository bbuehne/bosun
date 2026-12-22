using Bosun.Health;
using Bosun.Rclone;
using Bosun.Rclone.Process;
using Bosun.Supervisor;
using Bosun.Watchdog;
using Microsoft.Extensions.Logging;

namespace Bosun.Repair;

/// <summary>
/// The three one-click repairs (bs-aoz, ADR-020 Decision 5): <b>Restart rclone</b>, <b>Unmount all and
/// re-probe</b> and <b>Restart Bosun</b>. One instance serves the tray's Repair menu and the health
/// banner's buttons through <see cref="UI.Tray.HostActionDispatcher"/>, so the two cannot behave
/// differently (ADR-018).
/// </summary>
/// <remarks>
/// <para>
/// <b>What each one touches.</b> None of them calls <c>mount/mount</c> or <c>mount/unmount</c>.
/// <list type="bullet">
/// <item>Restart rclone asks <see cref="IRcloneProcessRestarter"/> for a fresh rcd. The supervisor
/// learns the old mounts are gone from the Healthy transition's reconciliation, never from this class.</item>
/// <item>Unmount all calls <see cref="IMountSupervisor.RepairAllAsync"/> and nothing else on the
/// supervisor. Only the supervisor unmounts.</item>
/// <item>Restart Bosun calls <see cref="IAppRestarter"/> with <see cref="RestartKind.Manual"/>. This class
/// has no reference to the watchdog's restart history, so a manual restart cannot be counted against its
/// hourly limit. That is by construction rather than by a condition somewhere.</item>
/// </list>
/// </para>
/// <para>
/// <b>Double clicks.</b> Each repair has its own in-flight flag; a second request for the same repair
/// while one is running is ignored (logged at Debug). They are separate so that a stuck Unmount all
/// (a stalled supervisor never answers) cannot stop the user using Restart Bosun, which is the repair
/// for exactly that.
/// </para>
/// <para>
/// <b>Threading.</b> Call these on the UI thread, as <c>CopyDiagnosticsCommand</c> is called: the
/// continuations after an <c>await</c> resume there. The confirmation is
/// asked through <see cref="IRepairPrompt.ConfirmAsync"/>, which shows it later, from the dispatcher and
/// with the main window as owner (bs-3hx), so a click handler never blocks on it. They never throw, so a
/// click handler can fire and forget.
/// </para>
/// </remarks>
public sealed class RepairCommands
{
    /// <summary>The longest <c>probe_timeout_seconds</c> the configuration allows (kept in step with
    /// <c>ConfigValidator</c>'s own limit, which is private). A repair does not know the configured value, so it
    /// budgets for the worst.</summary>
    private static readonly TimeSpan LongestProbeTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Slack for the supervisor's own bookkeeping and for a command queued behind another.</summary>
    private static readonly TimeSpan SupervisorSlack = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long "Unmount all" waits for the supervisor before it stops waiting and tells the user (bs-745r). The
    /// command works through the hosts one at a time, so the limit is the sum of what each can legitimately take,
    /// from the timeouts of the calls it makes, not a fixed number:
    /// <list type="bullet">
    /// <item>A mounted host is drained in one step: <c>mount/unmount</c> and the <c>mount/listmounts</c> that
    /// verifies it, and, because the first call may itself have outlasted the drain's own limit, the forced
    /// unmount and its verification once more. A drain that still is not confirmed does not hold the command (it
    /// retries on its own schedule).</item>
    /// <item>Every other enabled host is re-probed in the command: a shallow probe, the deep probe before a mount, and,
    /// for a host that was waiting to retry a failed mount, the <c>mount/mount</c> itself. A host drained here is
    /// re-enabled afterwards, outside the command.</item>
    /// </list>
    /// Past this the supervisor cannot be doing what it was asked: it is stalled, or its rcd is. The watchdog restarts
    /// a stalled supervisor after 3 minutes, which is longer than a few hosts need on a healthy machine.
    /// </summary>
    public static TimeSpan SupervisorTimeoutFor(int mountedHosts, int otherEnabledHosts)
    {
        var drain = (RcloneClient.UnmountTimeout + RcloneClient.ListMountsTimeout) * 2;
        var reprobe = (LongestProbeTimeout * 2) + RcloneClient.MountTimeout;
        return (drain * Math.Max(mountedHosts, 0)) + (reprobe * Math.Max(otherEnabledHosts, 0)) + SupervisorSlack;
    }

    private readonly IMountSupervisor supervisor;
    private readonly Func<IRcloneProcessRestarter?> rclone;
    private readonly Func<IAppRestarter?> appRestarter;
    private readonly IRepairPrompt prompt;
    private readonly TimeProvider timeProvider;
    private readonly IAppHealth? health;
    private readonly ILogger<RepairCommands>? logger;

    private int restartingRclone;
    private int unmountingAll;
    private int restartingBosun;

    public RepairCommands(
        IMountSupervisor supervisor,
        Func<IRcloneProcessRestarter?> rclone,
        Func<IAppRestarter?> appRestarter,
        IRepairPrompt prompt,
        TimeProvider timeProvider,
        IAppHealth? health = null,
        ILogger<RepairCommands>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentNullException.ThrowIfNull(rclone);
        ArgumentNullException.ThrowIfNull(appRestarter);
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(timeProvider);

        this.supervisor = supervisor;
        this.rclone = rclone;
        this.appRestarter = appRestarter;
        this.prompt = prompt;
        this.timeProvider = timeProvider;
        this.health = health;
        this.logger = logger;
    }

    public bool IsRestartingRclone => Volatile.Read(ref restartingRclone) == 1;

    public bool IsUnmountingAll => Volatile.Read(ref unmountingAll) == 1;

    public bool IsRestartingBosun => Volatile.Read(ref restartingBosun) == 1;

    /// <summary>Runs the repair for <paramref name="kind"/>. <see cref="RepairActionKind.DismissNotice"/> is
    /// not a repair and is not handled here.</summary>
    public Task RunAsync(RepairActionKind kind) => kind switch
    {
        RepairActionKind.RestartRclone => RestartRcloneAsync(),
        RepairActionKind.UnmountAllAndReprobe => UnmountAllAsync(),
        RepairActionKind.RestartBosun => RestartBosunAsync(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a repair action."),
    };

    /// <summary>Restart rclone: confirms first only if mounted drives would be disconnected.</summary>
    public async Task RestartRcloneAsync()
    {
        if (!TryEnter(ref restartingRclone, "Restart rclone"))
        {
            return;
        }

        try
        {
            var restarter = rclone();
            if (restarter is null)
            {
                logger?.LogWarning("Repair: Restart rclone was requested, but rclone is not being managed (startup did not get as far as starting it)");
                prompt.ShowError(
                    "Restart rclone",
                    "rclone was never started, so there is nothing to restart. Look at the message in the Bosun window for why, then use Restart Bosun.");
                return;
            }

            var mounted = MountedDrives();
            if (mounted.Count > 0)
            {
                var answer = await prompt.ConfirmAsync(
                    "Restart rclone",
                    $"Restarting rclone disconnects the mounted drive(s) {string.Join(", ", mounted)}. Anything being copied to or from them is interrupted.\n\n" +
                    "Bosun reconnects persistent hosts once they pass a fresh check; on-demand hosts stay disconnected until you mount them.\n\nRestart rclone?").ConfigureAwait(true);
                if (answer != RepairConfirmation.Confirmed)
                {
                    LogNotConfirmed("Restart rclone", answer, mounted.Count);
                    return;
                }
            }

            logger?.LogInformation(
                "Repair: restarting rclone at the user's request; {Mounted} mounted drive(s) will be dropped and reconciled from scratch. {Health}",
                mounted.Count,
                DescribeHealth());

            // bs-z9e: tell the supervisor first, so the reconciliation that follows the restart records
            // the dropped drives as a repair (silent), not as an rcd crash (toast). The restarter never
            // reaches the supervisor itself, and a crash restart does not come through here.
            supervisor.NoteUserRequestedRcloneRestart();

            bool healthy;
            try
            {
                healthy = await restarter.RestartAsync().ConfigureAwait(true);
            }
            finally
            {
                // bs-zhj1: the mark is held for the whole restart; its expiry starts now, however it ended.
                supervisor.NoteRcloneRestartFinished();
            }

            if (healthy)
            {
                logger?.LogInformation("Repair: rclone restarted and is healthy; every host is being reconciled from scratch");
            }
            else
            {
                // Not an error dialog: the banner already names the real cause (port held, 401, ...).
                logger?.LogWarning("Repair: rclone was restarted but did not become healthy; the health banner shows why");
            }
        }
        catch (Exception ex)
        {
            Fail("Restart rclone", "Bosun could not restart rclone.", ex);
        }
        finally
        {
            Volatile.Write(ref restartingRclone, 0);
        }
    }

    /// <summary>Unmount all and re-probe. Confirms first if any drive is mounted.</summary>
    public async Task UnmountAllAsync()
    {
        if (!TryEnter(ref unmountingAll, "Unmount all & re-probe"))
        {
            return;
        }

        try
        {
            var mounted = MountedDrives();
            if (mounted.Count > 0)
            {
                var answer = await prompt.ConfirmAsync(
                    "Unmount all & re-probe",
                    $"This disconnects every mounted drive ({string.Join(", ", mounted)}). Anything being copied to or from them is interrupted.\n\n" +
                    "Bosun then checks every host again. Persistent hosts reconnect once they pass the check; on-demand hosts stay disconnected until you mount them. " +
                    "A host you unmounted yourself stays unmounted.\n\nUnmount all?").ConfigureAwait(true);
                if (answer != RepairConfirmation.Confirmed)
                {
                    LogNotConfirmed("Unmount all & re-probe", answer, mounted.Count);
                    return;
                }
            }

            logger?.LogInformation(
                "Repair: unmount all and re-probe at the user's request; draining {Mounted} mounted drive(s) through the supervisor, then re-probing every host. {Health}",
                mounted.Count,
                DescribeHealth());

            var limit = SupervisorTimeoutFor(mounted.Count, EnabledHostsNotMounted());
            using var timeout = new CancellationTokenSource();
            using var timer = timeProvider.CreateTimer(
                static state => ((CancellationTokenSource)state!).Cancel(), timeout, limit, Timeout.InfiniteTimeSpan);

            try
            {
                await supervisor.RepairAllAsync(timeout.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                logger?.LogError(
                    "Repair: 'unmount all and re-probe' did not finish within {Timeout}; the supervisor may be stalled. The " +
                    "request is cancelled: it stops before the next host if it has started, and does not run if it has not",
                    limit);
                // Not "nothing was unmounted": the supervisor may have drained some hosts before it stopped
                // answering, and the request may have been working through them when the limit passed.
                prompt.ShowError(
                    "Unmount all & re-probe",
                    "Unmount all & re-probe did not finish within " + (int)limit.TotalSeconds + " seconds, so Bosun stopped waiting for it. " +
                    "Some drives may already be unmounted, and Bosun's mount supervisor may be stalled. " +
                    "The Bosun window shows what is mounted now. If a drive stays stuck, use Restart Bosun.");
                return;
            }

            logger?.LogInformation("Repair: unmount all and re-probe was accepted by the supervisor");
        }
        catch (RepairRefusedException ex)
        {
            // A refusal the supervisor made on purpose (bs-mhs), like a refused Mount click: say what
            // happened, in the dialog every other answer to a click uses; the log needs no stack trace.
            logger?.LogInformation("Repair: unmount all and re-probe was refused: {Reason}", ex.Reason);
            ShowRefusal("Unmount all & re-probe", $"Nothing was unmounted: {ex.Reason.Trim().TrimEnd('.')}.");
        }
        catch (RepairStoppedException ex)
        {
            // bs-5ga.2: the supervisor began the repair and a suspend cut it short. Unlike a refusal, some
            // of it ran, so the message must not say "nothing was unmounted". Same dialog, same fail-soft
            // path (ShowRefusal never throws), so a click that lands as the machine goes to sleep is safe.
            logger?.LogInformation("Repair: unmount all and re-probe was stopped partway: {Reason}", ex.Reason);
            ShowRefusal(
                "Unmount all & re-probe",
                $"Unmount all & re-probe was stopped: {ex.Reason.Trim().TrimEnd('.')}. " +
                "Drives still mounted are disconnected for the sleep, and Bosun checks every host again when the computer wakes.");
        }
        catch (SupervisorStoppedException ex)
        {
            // The supervisor's loop ended (bs-6to): a command waiting on it is failed, which may be before or after it
            // began. Say that it could not finish, not that nothing happened.
            Fail("Unmount all & re-probe", "Bosun's mount supervisor has stopped, so the repair could not finish. Use Restart Bosun.", ex);
        }
        catch (Exception ex)
        {
            Fail("Unmount all & re-probe", "Bosun could not unmount and re-probe the hosts.", ex);
        }
        finally
        {
            Volatile.Write(ref unmountingAll, 0);
        }
    }

    /// <summary>Restart Bosun: always confirms. Never touches the watchdog's restart history.</summary>
    public async Task RestartBosunAsync()
    {
        if (!TryEnter(ref restartingBosun, "Restart Bosun"))
        {
            return;
        }

        try
        {
            var restarter = appRestarter();
            if (restarter is null)
            {
                logger?.LogWarning("Repair: Restart Bosun was requested, but no restarter is available");
                prompt.ShowError("Restart Bosun", "Bosun cannot restart itself in this state. Exit it from the tray menu and start it again.");
                return;
            }

            var mounted = MountedDrives();
            var drives = mounted.Count > 0
                ? $"Mounted drives ({string.Join(", ", mounted)}) disconnect when Bosun closes, and persistent hosts reconnect once the new Bosun has checked them. "
                : string.Empty;
            var answer = await prompt.ConfirmAsync(
                "Restart Bosun",
                $"Bosun will close and start again. {drives}Its window opens when it is back.\n\nRestart Bosun?").ConfigureAwait(true);
            if (answer != RepairConfirmation.Confirmed)
            {
                LogNotConfirmed("Restart Bosun", answer, mounted.Count);
                return;
            }

            logger?.LogInformation(
                "Repair: restarting Bosun at the user's request ({Mounted} mounted drive(s)); this is a manual restart and is not counted against the watchdog's limit. {Health}",
                mounted.Count,
                DescribeHealth());

            var started = await restarter.RestartAsync(
                "restart requested by the user from the Repair menu", RestartKind.Manual, CancellationToken.None).ConfigureAwait(true);
            if (!started)
            {
                logger?.LogError("Repair: Restart Bosun failed; the replacement could not be launched and this instance is still running");
                prompt.ShowError(
                    "Restart Bosun",
                    "Bosun could not start a replacement, so it is still running. The log has the reason.");
            }
        }
        catch (Exception ex)
        {
            Fail("Restart Bosun", "Bosun could not restart itself.", ex);
        }
        finally
        {
            Volatile.Write(ref restartingBosun, 0);
        }
    }

    /// <summary>
    /// Logs why a repair did not run after its confirmation. "By the user" is claimed only for an explicit
    /// No: a dialog that closed with no answer (bs-3hx) is not the user's decision, and logging it as one
    /// sent the first diagnosis the wrong way.
    /// </summary>
    private void LogNotConfirmed(string action, RepairConfirmation answer, int mounted)
    {
        if (answer == RepairConfirmation.Declined)
        {
            logger?.LogInformation(
                "Repair: {Action} was declined (the user answered No at the confirmation); the repair did not run ({Mounted} mounted drive(s))",
                action,
                mounted);
        }
        else
        {
            logger?.LogWarning(
                "Repair: {Action} was not confirmed (the confirmation closed without an answer); the repair did not run ({Mounted} mounted drive(s))",
                action,
                mounted);
        }
    }

    private bool TryEnter(ref int flag, string name)
    {
        if (Interlocked.Exchange(ref flag, 1) == 1)
        {
            logger?.LogDebug("Repair: {Action} is already running; the extra request was ignored", name);
            return false;
        }

        return true;
    }

    private void ShowRefusal(string title, string message)
    {
        try
        {
            prompt.ShowError(title, message);
        }
        catch (Exception promptEx)
        {
            logger?.LogError(promptEx, "Could not show the refusal of '{Title}' to the user", title);
        }
    }

    private void Fail(string title, string message, Exception ex)
    {
        logger?.LogError(ex, "Repair: {Title} failed", title);
        try
        {
            prompt.ShowError(title, $"{message}{Environment.NewLine}{Environment.NewLine}{ex.Message}");
        }
        catch (Exception promptEx)
        {
            logger?.LogError(promptEx, "Could not show the failure of '{Title}' to the user", title);
        }
    }

    /// <summary>How many enabled hosts are not mounted, from the supervisor's read-only snapshot: the hosts the
    /// repair re-probes itself.</summary>
    private int EnabledHostsNotMounted()
    {
        try
        {
            return supervisor.GetSnapshot().Count(h =>
                h.AdministrativelyEnabled && h.State is not (MountState.Mounted or MountState.Mounting));
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Repair: could not read the hosts from the supervisor snapshot");
            return 0;
        }
    }

    /// <summary>The drive letters currently mounted or mounting, from the supervisor's read-only snapshot.</summary>
    private List<string> MountedDrives()
    {
        try
        {
            return supervisor.GetSnapshot()
                .Where(h => h.State is MountState.Mounted or MountState.Mounting)
                .Select(h => h.Drive ?? h.HostKey)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Repair: could not read the mounted drives from the supervisor snapshot");
            return [];
        }
    }

    private string DescribeHealth()
    {
        var current = health?.Current;
        if (current is null || current.Issues.Count == 0)
        {
            return "Health: OK.";
        }

        return $"Health: {current.Level} ({string.Join(", ", current.Issues.Select(i => i.Code))}).";
    }
}
