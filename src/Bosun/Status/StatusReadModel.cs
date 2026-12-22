using Bosun.Configuration;
using Bosun.Logging;
using Bosun.Supervisor;
using Microsoft.Extensions.Logging;

namespace Bosun.Status;

/// <summary>
/// Real <see cref="IStatusReadModel"/> (bs-ww9.6): polls <see cref="IMountSupervisor.GetSnapshot"/>,
/// <see cref="IMountSupervisor.GetTransitionHistory"/> and <see cref="IHostConfigStore.Current"/> on a
/// timer, runs each host through
/// <see cref="StatusDerivation.DeriveRow"/>, and publishes the result as <see cref="Current"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why polling, not a change event.</b> <see cref="IMountSupervisor"/> deliberately exposes no
/// "something changed" event (see its own remarks: commands and timer callbacks all funnel through
/// one internal channel, and <see cref="IMountSupervisor.GetSnapshot"/> is documented as a
/// point-in-time read from an arbitrary thread). Wiring a push event out of that channel would mean
/// either marshalling supervisor-internal state across threads on every single transition (exactly
/// the cross-thread-mutation hazard the channel exists to avoid) or debouncing/coalescing bursts of
/// transitions into UI-friendly updates -- which is just polling with extra steps and its own new
/// race conditions. Polling on a plain <see cref="TimeProvider"/> timer sidesteps all of that: each
/// tick does one clean, already-thread-safe read of the supervisor's snapshot surfaces
/// (<see cref="IMountSupervisor.GetSnapshot"/> and <see cref="IMountSupervisor.GetTransitionHistory"/>,
/// each documented as safe to call from any thread) and composes them with the current config into one
/// atomically-published <see cref="StatusSnapshot"/>.
/// </para>
/// <para>
/// <b>No session count (bs-jifz).</b> Rows used to carry a count of live <c>ssh.exe</c> sessions, read through
/// <c>ISessionMonitor</c> on every tick. That is a CIM query and a TCP-table read -- not in memory, and with no
/// timeout -- and nothing displayed the number. Every tick now reads only memory, so a hung WMI can no longer
/// freeze the tray and window on old state. <c>ISessionMonitor</c> itself stays, for whatever shows sessions later;
/// it should be polled slowly, with a timeout, and never on the UI thread.
/// </para>
/// <para>
/// <b>A poll never throws and never overlaps (bs-jifz).</b> The tick runs on a timer thread, where an
/// exception ends the process with drives mounted. A failed poll is logged (once, then as a reminder) and the
/// previous snapshot stays; a tick that finds the previous one still running is skipped.
/// </para>
/// <para>
/// <b>Why <see cref="PollInterval"/> is what it is.</b> This is a UI refresh cadence, not a
/// correctness timer -- nothing here participates in Invariant I1/I2. ADR-018's stated reason a
/// status window exists at all is "watching state change during a resume": the acceptance test is a
/// human watching the window while the machine wakes up, so the interval needs to feel live against
/// that observer, not against any protocol timeout. One second is comfortably faster than anything
/// it is reporting on -- the fastest thing that can happen is a probe timing out
/// (<c>global.probe_timeout_seconds</c>, default 5s) or a drain retry (<c>DrainRetryInterval</c>,
/// 5s) -- while staying cheap: every read polled is an in-memory snapshot with no I/O
/// (<see cref="IMountSupervisor.GetSnapshot"/>'s own remarks), so polling it every second costs
/// nothing meaningful even for a window nobody is looking at. Not sub-second, because nothing in the
/// system can change faster than that and it would just be wasted wakeups on a background timer that
/// (per ADR-018) is running even while the window is hidden.
/// </para>
/// </remarks>
public sealed class StatusReadModel : IStatusReadModel
{
    /// <summary>UI refresh cadence -- see the class remarks for why 1 second. Same category as
    /// <c>MountSupervisor.ReconciliationInterval</c>: a deliberately hardcoded constant, not
    /// config-driven (docs/CONFIG-SCHEMA.md has no setting for it, and it is not a value that feeds
    /// a safety decision).</summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private readonly IMountSupervisor supervisor;
    private readonly IHostConfigStore configStore;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<StatusReadModel> logger;

    // bs-qwv: host key -> why that host's rclone remote could not be set up, read fresh on every
    // poll from StartupReadiness.ProvisioningFailuresByHost. A function, not a copy, so a
    // re-provision (rclone restart, config change) that clears or changes a failure is picked up on
    // the next poll with no event wiring. Null means "no source" (tests, a host without startup).
    private readonly Func<IReadOnlyDictionary<string, string>>? provisioningFailures;

    // bs-qcs: this runs every second, so a condition that persists must not log every second.
    private readonly RepeatingFaultLogger repeatingFaults;

    private ITimer? timer;
    private volatile StatusSnapshot current;

    // 1 while a poll is running; a tick that finds it set is skipped (bs-jifz).
    private int polling;

    public StatusReadModel(
        IMountSupervisor supervisor,
        IHostConfigStore configStore,
        TimeProvider timeProvider,
        ILogger<StatusReadModel> logger,
        Func<IReadOnlyDictionary<string, string>>? provisioningFailures = null)
    {
        this.provisioningFailures = provisioningFailures;
        this.supervisor = supervisor;
        this.configStore = configStore;
        this.timeProvider = timeProvider;
        this.logger = logger;
        repeatingFaults = new RepeatingFaultLogger(timeProvider);

        // Seeded synchronously so Current is a real snapshot even if a caller reads it before ever
        // calling Start() -- see IStatusReadModel.Current's remarks. In memory only, so cheap on the UI thread;
        // and if even that fails, the empty snapshot stands until the first poll, rather than the UI not being built.
        current = TryRecompute() ?? StatusSnapshot.Empty;
    }

    public StatusSnapshot Current => current;

    public event EventHandler? Changed;

    public void Start() => timer ??= timeProvider.CreateTimer(_ => Poll(), null, PollInterval, PollInterval);

    public void Stop()
    {
        timer?.Dispose();
        timer = null;
    }

    public void Dispose() => Stop();

    private void Poll()
    {
        // A tick that finds the previous one still running is skipped, never stacked behind it.
        if (Interlocked.CompareExchange(ref polling, 1, 0) != 0)
        {
            return;
        }

        try
        {
            if (TryRecompute() is not { } next)
            {
                return;
            }

            current = next;
        }
        finally
        {
            Volatile.Write(ref polling, 0);
        }

        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            // A subscriber's fault must not end the process from a timer thread either.
            logger.LogRepeatingFault(
                repeatingFaults, "status-subscriber", ex.GetType().Name, LogLevel.Warning, ex,
                "Status poll: a Changed subscriber threw", "Status poll", "a Changed subscriber threw");
        }
    }

    /// <summary>One poll, or null when it failed (logged; the caller keeps the previous snapshot).</summary>
    private StatusSnapshot? TryRecompute()
    {
        try
        {
            var snapshot = Recompute();
            logger.LogFaultRecovered(repeatingFaults, "status-poll", "Status poll");
            return snapshot;
        }
        catch (Exception ex)
        {
            logger.LogRepeatingFault(
                repeatingFaults, "status-poll", ex.GetType().Name, LogLevel.Error, ex,
                "Status poll failed; the window and tray keep the previous status until a poll succeeds",
                "Status poll", ex.Message);
            return null;
        }
    }

    private StatusSnapshot Recompute()
    {
        var snapshots = supervisor.GetSnapshot();
        var hosts = configStore.Current.Hosts;
        var failures = provisioningFailures?.Invoke();

        var rows = new List<HostStatusRow>(snapshots.Count);
        foreach (var snapshot in snapshots)
        {
            if (!hosts.TryGetValue(snapshot.HostKey, out var hostConfig))
            {
                // bs-8y7x: a host deleted while its drive is up (or draining) keeps its row until the drive is
                // gone; the supervisor holds the host until the unmount is confirmed.
                if (snapshot.State is MountState.Mounted or MountState.Mounting or MountState.Draining)
                {
                    logger.LogFaultRecovered(repeatingFaults, "status-drift:" + snapshot.HostKey, $"Status poll: {snapshot.HostKey}");
                    rows.Add(StatusDerivation.DeriveRemovedRow(snapshot));
                    continue;
                }

                // The supervisor applies config reloads while running (bs-7ck), and a removed host whose drive was
                // up is handled above. Any other row with no config entry is a moment between the two updates; one that
                // stays means the supervisor's host set and the config store's have drifted, which is worth knowing
                // about. Skip it rather than throwing out of a background poll timer; the repeating-fault log below
                // reports it once, and says when it recovers.
                var message =
                    $"Status poll: {snapshot.HostKey} is in the supervisor's snapshot but not in the current config; " +
                    "skipping its row";
                logger.LogRepeatingFault(
                    repeatingFaults, "status-drift:" + snapshot.HostKey, "not in config", LogLevel.Warning, null,
                    message, $"Status poll: {snapshot.HostKey}", "in the supervisor's snapshot but not in the config");
                continue;
            }

            logger.LogFaultRecovered(repeatingFaults, "status-drift:" + snapshot.HostKey, $"Status poll: {snapshot.HostKey}");

            string? provisioningFailure = null;
            failures?.TryGetValue(snapshot.HostKey, out provisioningFailure);
            rows.Add(StatusDerivation.DeriveRow(snapshot, hostConfig, provisioningFailure));
        }

        return new StatusSnapshot
        {
            Rows = rows,
            Health = StatusDerivation.DeriveAggregateHealth(rows),
            RecentTransitions = supervisor.GetTransitionHistory(),
            CapturedAtUtc = timeProvider.GetUtcNow(),
        };
    }
}
