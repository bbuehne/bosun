using System.Net.NetworkInformation;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Bosun.SystemEventIntegration;

/// <summary>
/// Real <see cref="ISystemEventSource"/> (bs-0wz): wraps <c>Microsoft.Win32.SystemEvents</c> and
/// <c>System.Net.NetworkInformation.NetworkChange</c> behind the seam docs/ARCHITECTURE.md §3
/// describes.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why network-change coalescing lives here, not in the adapter (E6b).</b>
/// <c>NetworkChange.NetworkAddressChanged</c> fires several times for one physical transition --
/// adapter down, DHCP release/renew, adapter up -- because Windows raises one notification per
/// intermediate link-layer state, not one per "the network changed" from a user's point of view.
/// A link flap or an adapter reset can produce a burst of four or five raw events within well
/// under a second. That burst is a property of <c>NetworkChange</c> itself, not of anything the consumer of this
/// interface does with the result -- every current and future subscriber of
/// <see cref="ISystemEventSource.NetworkAddressChanged"/> would otherwise have to reimplement the
/// same debounce independently. So the debounce is applied once, here, and everything downstream
/// (currently just <see cref="SystemEventSupervisorAdapter"/>) sees exactly one event per settled
/// transition and can treat it as a single trigger without its own timing logic. The debounce uses
/// the injected <see cref="TimeProvider"/> (trailing-edge: each raw event restarts the window; the
/// public event fires once the window elapses with no further raw events), so it is fully
/// deterministic and unit-tested with a fake clock -- see
/// <c>Bosun.Tests.SystemEventIntegration.Win32SystemEventSourceTests</c>.
/// </para>
/// <para>
/// <b>The debounce is bounded (bs-u4a item 2).</b> A purely trailing-edge debounce defers
/// indefinitely if raw events keep arriving faster than the quiet period -- a flapping link, and
/// network interruption is one of the two failure modes this project exists for. So the window is
/// capped: the public event fires <i>at the latest</i> <see cref="DefaultMaxNetworkChangeDeferral"/>
/// after the FIRST raw event of a burst, however many more arrive. A burst starts with the first raw
/// event after the previous public event; firing ends it. Both numbers are in docs/ARCHITECTURE.md §3.
/// </para>
/// <para>
/// <b>Why <see cref="ISystemEventRegistrar"/> instead of subscribing to the static classes
/// directly.</b> See that interface's remarks: it is what lets the filtering logic below
/// (<c>PowerModes.StatusChange</c> is not Suspend/Resume and must be ignored; only
/// <c>SessionSwitchReason.SessionLock</c> is acted on) and the subscribe-once/unsubscribe-on-dispose
/// discipline be proven deterministically in the default test suite via a spy, without touching the
/// real static <c>SystemEvents</c>/<c>NetworkChange</c> classes at all.
/// </para>
/// <para>
/// <b>Automatic resume (ADR-026, bs-4gv).</b> <c>SystemEvents.PowerModeChanged</c> raises
/// <c>Resume</c> for <c>PBT_APMRESUMESUSPEND</c> (sent only once a user is present) but nothing for
/// <c>PBT_APMRESUMEAUTOMATIC</c> (0x12, sent on every resume). A wake with nobody at the machine
/// (Wake-on-LAN, a wake timer) therefore left Bosun suspended. <see cref="Start"/> also registers for
/// the raw broadcasts through <see cref="ISystemEventRegistrar.TryRegisterPowerBroadcast"/> and turns
/// 0x12, and only 0x12, into the same <see cref="Resume"/>. Suspend still comes only from
/// <c>SystemEvents</c>; the broadcast's own suspend value is ignored, so the suspend-unmount path is
/// exactly what it was. A failed registration is logged and Bosun carries on with <c>SystemEvents</c>
/// alone.
/// </para>
/// <para>
/// <b>One <see cref="Resume"/> per wake, decided on state, not time.</b> One wake normally produces
/// both 0x12 and a <c>SystemEvents</c> resume, on two different threads, in either order, and the
/// second can arrive minutes after the first (an unattended wake, then someone sits down). Forwarding
/// a resume from one source remembers "expect a duplicate from the other source"; the next resume from
/// that other source consumes the memory and is dropped instead of forwarded. A <see cref="Suspend"/>
/// clears both memories, since it starts a new cycle. A resume with nothing remembered is always
/// forwarded, including one with no <see cref="Suspend"/> before it (Bosun missed the suspend, or a
/// critical-battery suspend sent none): the supervisor's resume is a safe re-derivation, so a possible
/// duplicate costs one extra pass while a dropped resume would leave drives unchecked. A second
/// <see cref="Suspend"/> while already suspended is forwarded unchanged and is harmless
/// (<c>IMountSupervisor.SuspendAsync</c> sets an already-set state again).
/// </para>
/// <para>
/// <b>Leak prevention.</b> <c>SystemEvents</c> holds every subscriber via a <i>static</i> event.
/// Constructing (and discarding) a <see cref="Win32SystemEventSource"/> without calling
/// <see cref="Dispose"/> would keep this instance -- and everything it transitively references --
/// alive for the remaining lifetime of the process, even though nothing else holds a reference to
/// it. <see cref="Dispose"/> removes every handler this instance added, exactly once, and is safe to
/// call multiple times or before <see cref="Start"/> was ever called.
/// </para>
/// </remarks>
public sealed class Win32SystemEventSource : ISystemEventSource
{
    /// <summary>How long a settled network transition must go quiet before the public event fires.
    /// No config field exists for this (docs/CONFIG-SCHEMA.md has nothing network-debounce shaped);
    /// a fixed internal constant, same treatment as <c>MountSupervisor</c>'s
    /// <c>DrainRetryInterval</c>/<c>DrainConfirmTimeout</c> -- flagged as discovered work in the
    /// delivery report rather than silently treated as tunable-via-config.</summary>
    private static readonly TimeSpan DefaultNetworkChangeDebounce = TimeSpan.FromMilliseconds(750);

    /// <summary>The longest the public event may be deferred, counted from the first raw event of a
    /// burst (bs-u4a item 2). Without it a link flapping faster than
    /// <see cref="DefaultNetworkChangeDebounce"/> would defer the event forever. Fixed, like the
    /// debounce, not configurable.</summary>
    private static readonly TimeSpan DefaultMaxNetworkChangeDeferral = TimeSpan.FromSeconds(5);

    private readonly ISystemEventRegistrar registrar;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan networkChangeDebounce;
    private readonly TimeSpan maxNetworkChangeDeferral;
    private readonly ILogger<Win32SystemEventSource> logger;
    private readonly object gate = new();

    /// <summary>Guards the two duplicate-resume memories below. Separate from <see cref="gate"/> on
    /// purpose: the raw broadcast callback takes this one on a system thread, while
    /// <see cref="Dispose"/> unregisters that callback, which can wait for one in flight; sharing
    /// a lock would deadlock them.</summary>
    private readonly object resumeGate = new();

    private readonly PowerModeChangedEventHandler powerModeHandler;
    private readonly SessionSwitchEventHandler sessionSwitchHandler;
    private readonly NetworkAddressChangedEventHandler networkAddressHandler;

    private ITimer? networkChangeDebounceTimer;

    /// <summary>The raw broadcast registration, or null if none (not started, failed, or disposed).
    /// Guarded by <see cref="gate"/>.</summary>
    private IDisposable? powerBroadcastRegistration;

    /// <summary>A resume was forwarded for the automatic-resume broadcast; the next
    /// <c>SystemEvents</c> resume is its duplicate. Guarded by <see cref="resumeGate"/>.</summary>
    private bool expectSystemEventsResumeDuplicate;

    /// <summary>A resume was forwarded for a <c>SystemEvents</c> resume; the next automatic-resume
    /// broadcast is its duplicate. Guarded by <see cref="resumeGate"/>.</summary>
    private bool expectAutomaticResumeDuplicate;

    /// <summary>When the first raw event of the burst now being debounced arrived; null when no
    /// burst is pending. Guarded by <see cref="gate"/>.</summary>
    private DateTimeOffset? networkBurstStartedUtc;
    private bool started;
    private volatile bool disposed;

    /// <summary><c>PBT_APMRESUMEAUTOMATIC</c> (winuser.h): the system is resuming, sent on every resume.</summary>
    internal const int PbtApmResumeAutomatic = 0x12;

    public event EventHandler? Suspend;
    public event EventHandler? Resume;
    public event EventHandler? NetworkAddressChanged;
    public event EventHandler? SessionLock;

    public Win32SystemEventSource(TimeProvider timeProvider, ILogger<Win32SystemEventSource> logger)
        : this(new RealSystemEventRegistrar(), timeProvider, DefaultNetworkChangeDebounce, logger, DefaultMaxNetworkChangeDeferral)
    {
    }

    /// <summary>Test/internal-only constructor: injects the registrar seam and lets the debounce
    /// window be shortened so tests never need to advance a fake clock by 750ms of simulated time
    /// just to prove the coalescing behaviour -- any positive window exercises the same code path.
    /// <paramref name="maxNetworkChangeDeferral"/> defaults to the production 5 s cap.</summary>
    internal Win32SystemEventSource(
        ISystemEventRegistrar registrar,
        TimeProvider timeProvider,
        TimeSpan networkChangeDebounce,
        ILogger<Win32SystemEventSource> logger,
        TimeSpan? maxNetworkChangeDeferral = null)
    {
        this.registrar = registrar;
        this.timeProvider = timeProvider;
        this.networkChangeDebounce = networkChangeDebounce;
        this.maxNetworkChangeDeferral = maxNetworkChangeDeferral ?? DefaultMaxNetworkChangeDeferral;
        this.logger = logger;

        // Captured once so the exact same delegate instance is passed to both Add* (Start) and
        // Remove* (Dispose) -- SystemEvents' add/remove is delegate-equality based, same as any
        // .NET event; passing a fresh lambda to Remove* would silently fail to unsubscribe anything.
        powerModeHandler = OnPowerModeChanged;
        sessionSwitchHandler = OnSessionSwitch;
        networkAddressHandler = OnRawNetworkAddressChanged;
    }

    public void Start()
    {
        lock (gate)
        {
            if (started || disposed)
            {
                return;
            }

            started = true;

            registrar.AddPowerModeChanged(powerModeHandler);
            registrar.AddSessionSwitch(sessionSwitchHandler);
            registrar.AddNetworkAddressChanged(networkAddressHandler);

            powerBroadcastRegistration = registrar.TryRegisterPowerBroadcast(OnPowerBroadcast, out var failure);
            if (powerBroadcastRegistration is null)
            {
                logger.LogWarning(
                    "Could not register for automatic-resume notifications ({Failure}); continuing with " +
                    "SystemEvents only, so a wake with no user input will not be noticed until the next " +
                    "keyboard or mouse input (bs-4gv)",
                    failure);
            }

            logger.LogInformation("Subscribed to system power/network/session events");
        }
    }

    public void Dispose()
    {
        IDisposable? registrationToDispose;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            registrationToDispose = powerBroadcastRegistration;
            powerBroadcastRegistration = null;

            if (started)
            {
                registrar.RemovePowerModeChanged(powerModeHandler);
                registrar.RemoveSessionSwitch(sessionSwitchHandler);
                registrar.RemoveNetworkAddressChanged(networkAddressHandler);

                logger.LogInformation("Unsubscribed from system power/network/session events");
            }

            networkChangeDebounceTimer?.Dispose();
            networkChangeDebounceTimer = null;
        }

        // Outside the lock: unregistering can wait for a broadcast callback in flight.
        registrationToDispose?.Dispose();
    }

    // ------------------------------------------------------------------------------------------
    // Raw handlers. These run on SystemEvents' own dedicated thread (PowerModeChanged,
    // SessionSwitch) or a thread-pool thread (NetworkAddressChanged) -- never the UI thread, and
    // every one of them must return fast: SystemEvents processes handlers for ALL subscribers in
    // the process on that one dedicated thread, so a slow handler here would stall every other
    // subscriber, not just this class's own downstream consumer. Every method below does nothing
    // but filter and re-raise (or, for network changes, arm a timer) -- no I/O, no awaiting.
    // ------------------------------------------------------------------------------------------

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        // SystemEvents raises from a copy of its handler list, so a raise already in flight when
        // Dispose unsubscribes can still arrive here. Nothing is raised after Dispose (bs-4gv),
        // matching OnPowerBroadcast.
        if (disposed)
        {
            return;
        }

        // PowerModeChanged also raises PowerModes.StatusChange (e.g. battery percentage, AC/DC
        // transitions) far more often than genuine suspend/resume -- only those two are meaningful
        // to this seam's contract.
        switch (e.Mode)
        {
            case PowerModes.Suspend:
                logger.LogInformation("System event: power suspend");
                lock (resumeGate)
                {
                    // A new cycle starts: whatever the last wake remembered no longer applies.
                    expectSystemEventsResumeDuplicate = false;
                    expectAutomaticResumeDuplicate = false;
                }

                Suspend?.Invoke(this, EventArgs.Empty);
                break;
            case PowerModes.Resume:
                bool duplicate;
                lock (resumeGate)
                {
                    duplicate = expectSystemEventsResumeDuplicate;
                    expectSystemEventsResumeDuplicate = false;
                    expectAutomaticResumeDuplicate = !duplicate;
                }

                if (duplicate)
                {
                    logger.LogInformation(
                        "System event: power resume ignored (already handled from the automatic-resume notification)");
                    break;
                }

                logger.LogInformation("System event: power resume");
                Resume?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    /// <summary>Raw <c>PowerRegisterSuspendResumeNotification</c> callback, on a system thread. Only
    /// <c>PBT_APMRESUMEAUTOMATIC</c> is acted on; every other value, including the broadcast's own
    /// suspend, is ignored so the suspend path stays exclusively <c>SystemEvents</c>'.</summary>
    private void OnPowerBroadcast(int powerBroadcastType)
    {
        if (disposed || powerBroadcastType != PbtApmResumeAutomatic)
        {
            return;
        }

        bool duplicate;
        lock (resumeGate)
        {
            duplicate = expectAutomaticResumeDuplicate;
            expectAutomaticResumeDuplicate = false;
            expectSystemEventsResumeDuplicate = !duplicate;
        }

        if (duplicate)
        {
            logger.LogInformation(
                "System event: automatic power resume ignored (already handled from the SystemEvents resume)");
            return;
        }

        logger.LogInformation("System event: automatic power resume (PBT_APMRESUMEAUTOMATIC)");
        Resume?.Invoke(this, EventArgs.Empty);
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            logger.LogInformation("System event: session lock (v1: reserved, no action)");
            SessionLock?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnRawNetworkAddressChanged(object? sender, EventArgs e)
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            // Trailing-edge debounce: every raw event restarts the window. The public event fires
            // once no further raw event arrives for networkChangeDebounce -- see the class remarks
            // for why this lives here rather than in the adapter.
            //
            // Bounded (bs-u4a item 2): the window is shortened so the fire time never passes
            // networkBurstStartedUtc + maxNetworkChangeDeferral. A timer with a zero due time
            // fires at once, which is right for an event that arrives at or past the cap.
            var now = timeProvider.GetUtcNow();
            networkBurstStartedUtc ??= now;
            var untilCap = networkBurstStartedUtc.Value + maxNetworkChangeDeferral - now;
            var delay = untilCap < networkChangeDebounce ? untilCap : networkChangeDebounce;
            if (delay < TimeSpan.Zero)
            {
                delay = TimeSpan.Zero;
            }

            networkChangeDebounceTimer?.Dispose();
            networkChangeDebounceTimer = timeProvider.CreateTimer(
                _ => FireNetworkAddressChanged(), null, delay, Timeout.InfiniteTimeSpan);
        }
    }

    private void FireNetworkAddressChanged()
    {
        lock (gate)
        {
            // The burst is over: the next raw event starts a new one with a fresh cap.
            networkBurstStartedUtc = null;
        }

        logger.LogInformation("System event: network address changed (settled after debounce, or capped)");
        NetworkAddressChanged?.Invoke(this, EventArgs.Empty);
    }
}
