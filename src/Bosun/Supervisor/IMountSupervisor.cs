namespace Bosun.Supervisor;

/// <summary>
/// Owns the per-host mount state machine specified in docs/ARCHITECTURE.md §4 (bs-psq). The
/// only component permitted to call <c>mount/mount</c> and <c>mount/unmount</c>
/// (<see cref="Rclone.IRcloneClient.MountAsync"/>, <see cref="Rclone.IRcloneClient.UnmountAsync"/>)
/// -- see the architectural-boundary remarks on <see cref="Rclone.IRcloneClient"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>One instance of the machine per configured host.</b> <see cref="StartAsync"/> builds the
/// host set from <see cref="Configuration.IHostConfigStore.Current"/> at the moment it is called;
/// config reloads while running are applied by <c>ConfigChangedAsync</c> (bs-7ck), host by host,
/// without restarting the app.
/// </para>
/// <para>
/// <b>System-event entry points.</b> <see cref="SuspendAsync"/>, <see cref="ResumeAsync"/>, and
/// <see cref="NetworkChangedAsync"/> implement the state-machine SIDE of docs/ARCHITECTURE.md §4
/// rule 5 and the Backoff section's reset triggers. Wiring the actual OS event sources
/// (<c>PowerModeChanged</c>, <c>NetworkAddressChanged</c>) to call these is E6's job
/// (<c>ISystemEventSource</c>), not this epic's -- these methods are the seam E6 wires into.
/// Likewise <see cref="OnRcloneRestartedAsync"/> is the seam for whichever DI wiring subscribes
/// to <c>RcloneProcessService.StatusChanged</c> (see its remarks on why every transition to
/// <c>Healthy</c> must reach this method).
/// </para>
/// </remarks>
public interface IMountSupervisor
{
    /// <summary>
    /// Builds the host set from the current config, adopts-or-clears any mounts already present
    /// (crash recovery, docs/ARCHITECTURE.md §6, run BEFORE anything else), then begins probing
    /// every administratively-enabled host. Safe to call once; a second call is a no-op.
    /// </summary>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>Stops scheduling further work. Does not proactively unmount -- ADR-004: mounts
    /// exist only while Bosun (and therefore the <c>rclone rcd</c> child it owns) is running, so
    /// process exit already tears them down; see the delivery report for the reasoning.</summary>
    Task StopAsync(CancellationToken cancellationToken = default);

    /// <summary>A point-in-time, read-only snapshot for the UI. Never mutate through this --
    /// commands are the only mutation path (docs/ARCHITECTURE.md §5: "UI reads a snapshot; the UI
    /// never mutates state directly, it posts commands to the same channel").</summary>
    IReadOnlyList<HostMountSnapshot> GetSnapshot();

    /// <summary>
    /// A point-in-time, read-only, <b>newest-first</b> copy of the supervisor's bounded in-memory
    /// transition history (bs-ww9.2, ADR-018 -- "why a window at all": the transition log is one
    /// of the two moments the window exists for). Same read-only seam and thread-safety discipline
    /// as <see cref="GetSnapshot"/> -- never mutate through this, and see
    /// <c>MountSupervisor.transitionHistory</c>'s remarks for why it is safe to call from any
    /// thread without going through the supervisor's serialised channel.
    /// </summary>
    /// <remarks>
    /// Bounded, deliberately (see <c>MountSupervisor.TransitionHistoryCapacity</c>): this is NOT
    /// the complete record. Once the capacity is exceeded, the oldest entries fall off and are
    /// gone from this method's view forever -- the rolling Serilog file
    /// (docs/OPERATIONS.md "Logs") remains the complete, durable history. This exists only so the
    /// window can answer "what happened while I was asleep" without the UI ever parsing Bosun's
    /// own log files (which would couple it to a format written for humans and show nothing until
    /// a file flushes).
    /// </remarks>
    IReadOnlyList<MountTransitionEntry> GetTransitionHistory();

    /// <summary>
    /// User- or persistent-tier-triggered mount request. No-op (logged) unless the host is
    /// currently <see cref="MountState.Ready"/> or <see cref="MountState.Unreachable"/> -- Invariant
    /// I1, docs/ARCHITECTURE.md §4 rule 1: nothing here bypasses "Mounting only from Ready".
    /// </summary>
    /// <remarks>
    /// Against an <see cref="MountState.Unreachable"/> host, this is never a silent no-op
    /// (docs/ARCHITECTURE.md §4 rule 8 / ADR-014): it resets the backoff ladder and probes
    /// immediately, mounting only if that probe passes. Throws <see cref="MountRequestRefusedException"/>
    /// if the probe it triggers fails.
    /// <para>
    /// While the system is suspended EVERY request throws <see cref="MountRequestRefusedException"/>
    /// with the reason "the system is suspended", whatever the host's state (Ready, Unreachable,
    /// Disabled, parked): refused outright, without probing and without touching any host state
    /// (Invariant I8 in reverse; bs-oly). In particular a refused request does NOT clear the
    /// host's <see cref="HostMountSnapshot.UserParked"/> flag; only a request that is actually
    /// attempted does. This is checked first of all. Automatic mount paths are separately held back
    /// by the gate in <c>TryBeginMountAsync</c> (bs-bv0).
    /// </para>
    /// <para>
    /// Throws <see cref="MountingUnavailableException"/> if mounting is currently unavailable
    /// process-wide (bs-yvw.1), checked before the host-specific rules above.
    /// </para>
    /// </remarks>
    Task RequestMountAsync(string hostKey, CancellationToken cancellationToken = default);

    /// <summary>User-triggered unmount. A host that is not currently <see cref="MountState.Mounting"/>
    /// or <see cref="MountState.Mounted"/> is not unmounted (logged, no drain) -- but in EVERY state
    /// the call clears the host's ADR-022 remount record (docs/ARCHITECTURE.md §4 rule 9a): the
    /// user said "take it down", so neither a suspend drain that is still running nor a remount
    /// that is waiting for mounting to become available may bring the drive back.</summary>
    Task RequestUnmountAsync(string hostKey, CancellationToken cancellationToken = default);

    /// <summary>Explicit "retry now" (Backoff section reset trigger): resets backoff and forces
    /// an immediate probe for a host currently <see cref="MountState.Ready"/> or
    /// <see cref="MountState.Unreachable"/>. No-op (logged) otherwise.</summary>
    Task RequestRetryNowAsync(string hostKey, CancellationToken cancellationToken = default);

    /// <summary>Resets the idle-unmount clock for an on-demand host (docs/ARCHITECTURE.md §4 rule
    /// 7). No-op unless the host is currently <see cref="MountState.Mounted"/>. Nothing outside the
    /// supervisor calls this: the supervisor produces the same effect itself when its periodic
    /// <c>vfs/stats</c> sample sees rclone's counters change (bs-obf, see
    /// <c>MountSupervisor.SampleVfsActivityAsync</c>).</summary>
    Task RecordActivityAsync(string hostKey, CancellationToken cancellationToken = default);

    /// <summary>Every host in <see cref="MountState.Mounted"/> or <see cref="MountState.Mounting"/>
    /// drains, then parks in <see cref="MountState.Disabled"/> until <see cref="ResumeAsync"/>
    /// (docs/ARCHITECTURE.md §4 rule 5). Returns promptly -- ISystemEventSource's suspend handler
    /// must complete quickly (docs/ARCHITECTURE.md §3); a drain that does not confirm immediately
    /// keeps retrying on its own schedule rather than blocking this call.
    /// <para>ADR-023 (bs-4in): the call does two things on the CALLER's thread before it queues
    /// anything -- it closes the Invariant I8 gate (no host mounts, and no host is enabled, from this
    /// moment, whatever is already queued ahead of the suspend), and it cancels the recurring tick that
    /// is running, so a hung probe or rc call in a routine check cannot make the suspend wait. It never
    /// throws and never blocks on the caller's thread (that thread is
    /// <c>Microsoft.Win32.SystemEvents</c>' notification thread in production). The budget counts from the
    /// moment this method is called (docs/ARCHITECTURE.md §4 rule 5), not from when the suspend is
    /// dequeued.</para></summary>
    Task SuspendAsync(CancellationToken cancellationToken = default);

    /// <summary>Every previously-enabled host re-probes immediately, bypassing backoff
    /// (docs/ARCHITECTURE.md §4 rule 5, Backoff section). That includes an on-demand host sitting in
    /// <see cref="MountState.Unreachable"/>: ADR-014's "stays dark" applies to the RECURRING backoff
    /// ladder only. Resume is one bounded probe per host, and leaving an on-demand row showing a stale
    /// <c>Unreachable</c> after the machine has changed networks is the sluggishness the reset exists
    /// to remove (docs/ARCHITECTURE.md §4 "Resume and network change do NOT inherit the tier split";
    /// pinned by <c>Resume_force_probes_an_Unreachable_on_demand_host_too</c>).
    /// <para>ADR-022 (rule 9a): an on-demand host the user had mounted when <see cref="SuspendAsync"/>
    /// drained it is mounted again if its first post-resume probe reaches
    /// <see cref="MountState.Ready"/> (<c>Ready -&gt; Mounting</c>, deep probe first). If mounting is
    /// unavailable or <c>rclone rcd</c> fails ADR-017's <c>core/version</c> gate at that moment, the
    /// remount is held back and the record kept (the ADR's 2026-11-01 amendment): the host is probed
    /// once more and mounted when <see cref="SetMountingAvailabilityAsync"/> reopens the gate or
    /// <see cref="OnRcloneRestartedAsync"/> / the reconciliation tick sees rcd answer. A first probe
    /// that fails drops the record.</para></summary>
    Task ResumeAsync(CancellationToken cancellationToken = default);

    /// <summary>Backoff resets and an immediate re-probe for every idle <see cref="MountState.Ready"/>
    /// host, and for every idle <see cref="MountState.Unreachable"/> host of either tier; an
    /// immediate forced probe for every <see cref="MountState.Mounted"/> host too (E6 bullet:
    /// "force-probe mounted hosts"). A <see cref="MountState.Disabled"/> host that is waiting to
    /// retry a failed mount is retried at once (ADR-012 Amendment 3 item 4); one that config has disabled is
    /// not touched. An on-demand
    /// host in <see cref="MountState.Unreachable"/> IS re-probed, for the same reason as
    /// <see cref="ResumeAsync"/>: ADR-014 tier-splits only the recurring ladder (pinned by
    /// <c>NetworkChanged_force_probes_an_Unreachable_on_demand_host_too</c>).</summary>
    Task NetworkChangedAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// "Unmount all and re-probe" (bs-aoz, ADR-020 Decision 5): a repair, not a preference. Every
    /// host in <see cref="MountState.Mounted"/> or <see cref="MountState.Mounting"/> drains through
    /// the ordinary drain path (unmount, verified against <c>mount/listmounts</c>); once a host's
    /// unmount is confirmed it re-enters <c>Disabled -&gt; Probing -&gt; Ready</c> like any other
    /// re-enable, so a persistent host remounts only after a fresh successful probe (Invariant I1)
    /// and an on-demand host rests in <see cref="MountState.Ready"/> until the user asks. Every
    /// idle host is re-probed immediately with its backoff reset.
    /// </summary>
    /// <remarks>
    /// <b>Parking (ADR-015; amended by ADR-020's bs-aoz amendment).</b> This command neither parks a
    /// host nor un-parks one. The drain is <c>DrainCause.Repair</c>, not a user unmount, so nothing
    /// that was unparked becomes parked. A host the user parked earlier is not mounted, so there is
    /// nothing to drain, and it stays parked (still probed): ADR-015 lets only an explicit action on
    /// that host clear a park, and a repair click for some other problem is not one.
    /// While the system is suspended (Invariant I8 in reverse) nothing is changed and the call throws
    /// <see cref="RepairRefusedException"/> (bs-mhs), so the caller can tell the user instead of the click
    /// appearing to succeed.
    /// <para><b>Stopped by a pending suspend (bs-5ga.2, ADR-023 amendment bs-5ga.1).</b> Once started, the
    /// repair stops before the next drain, or before the next host of its re-probe step, when a suspend
    /// becomes pending, and then throws <see cref="RepairStoppedException"/> rather than returning: a repair
    /// that only partly ran must not report success. Work already done stays done, the hosts it did not reach
    /// are left untouched for the suspend (drained as <c>DrainCause.Suspend</c>; an on-demand one gets its
    /// ADR-022 remount record and returns at wake), and no counter or backoff is changed. That is distinct
    /// from <see cref="RepairRefusedException"/>, which means nothing was started. A repair that completes
    /// before any suspend is pending returns normally.</para>
    /// <para><b>Stopped at the end (bs-5ga.5, maintainer decision A).</b> A suspend can also become pending
    /// during the LAST drain or the LAST re-probe, when nothing is left to skip. The drained hosts are
    /// re-enabled by a continuation queued behind this call, and both that continuation and the drain's
    /// completion refuse while a suspend is pending (ADR-023 decision 1), so such a host rests
    /// <see cref="MountState.Disabled"/> until resume and its re-probe did not happen. When the repair
    /// reaches its end with a suspend pending and a host it drained still waiting for its re-enable, it
    /// throws <see cref="RepairStoppedException"/> with the same reason, exactly as one stopped partway.
    /// The condition is that, not a bare "a suspend is pending": a repair that drained nothing and had every
    /// host re-probed before the suspend arrived did all of its work, and returns normally. Only what the
    /// caller is told changes; no state, counter or timer does. One window is not covered: a suspend that
    /// arrives after the call has returned but before the queued re-enable runs finds the repair already
    /// reported as complete.</para>
    /// </remarks>
    Task RepairAllAsync(CancellationToken cancellationToken = default);

    /// <summary>Call whenever <c>RcloneProcessService.StatusChanged</c> reports
    /// <c>RcloneProcessStatus.Healthy</c> -- including the very first start. A restarted
    /// <c>rclone rcd</c> knows nothing about mounts this supervisor believes are up
    /// (<c>mount/listmounts</c> on the fresh process returns empty), so this reconciles every
    /// host against reality immediately rather than waiting for the next tick. It is also the
    /// "rcd answers again" signal for an ADR-022 remount record held back because rcd failed the
    /// <c>core/version</c> gate at resume: the supervisor re-checks <c>core/version</c> itself and, if
    /// rcd answers, re-probes and remounts the waiting hosts.</summary>
    Task OnRcloneRestartedAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Call BEFORE a user-requested "Restart rclone" (bs-z9e). The restart drops every mount by design,
    /// and the reconciliation that follows would otherwise drain them as <c>DrainCause.Automatic</c> --
    /// indistinguishable from an rcd crash, and so announced as an unexpected unmount. While the mark is
    /// held, a reconciliation drain is recorded as <c>DrainCause.Repair</c> instead (silent in the tray,
    /// still logged and shown in the window), per the maintainer's decision in bs-p97.
    /// </summary>
    /// <remarks>
    /// The mark has no time limit while the restart runs, and must be closed by
    /// <see cref="NoteRcloneRestartFinished"/> when the restart returns, however it ends (bs-zhj1). It is
    /// bounded two ways, so it can never mute a later crash: it is cleared by the first
    /// <see cref="OnRcloneRestartedAsync"/> whose reconciliation completes, AT ANY TIME, including while the
    /// restart is still running (a real restart reports healthy before it returns); and, if nothing clears it,
    /// it expires on the supervisor's injected clock <c>MountSupervisor.UserRestartMarkLifetime</c> after the
    /// restart finished (a restart that never became healthy). Safe to call from any thread: it does not post to
    /// the command channel, so it cannot be ordered after the restart it announces.
    /// </remarks>
    void NoteUserRequestedRcloneRestart();

    /// <summary>
    /// Call when a restart announced by <see cref="NoteUserRequestedRcloneRestart"/> has returned, in a
    /// <c>finally</c> so it runs whether the restart succeeded, failed or threw (bs-zhj1). Starts the mark's
    /// <c>UserRestartMarkLifetime</c> expiry, unless a reconciliation has already consumed it or another
    /// restart is still running. Calls must pair with announcements; an extra finish is ignored. Safe to call
    /// from any thread.
    /// </summary>
    void NoteRcloneRestartFinished();

    /// <summary>
    /// Gates whether ANY host may enter <see cref="MountState.Mounting"/> (bs-yvw.1). Set by
    /// <see cref="Hosting.StartupOrchestrator"/> from WinFsp detection and <c>rclone rcd</c>
    /// health. Hosts still probe normally while unavailable, and never enter <c>Mounting</c> until
    /// this reports <see cref="MountingAvailability.IsAvailable"/> -- see the type's remarks. A
    /// transition from unavailable to available immediately attempts to mount every
    /// administratively-enabled, non-parked persistent host sitting in <see cref="MountState.Ready"/>,
    /// so recovery (e.g. <c>rclone rcd</c> restarting) does not require an app restart. The same
    /// transition also re-probes every on-demand host that holds an ADR-022 remount record
    /// (docs/ARCHITECTURE.md §4 rule 9a) and mounts those that are still <c>Ready</c>.
    /// </summary>
    Task SetMountingAvailabilityAsync(MountingAvailability availability, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reacts to a new, already-validated <see cref="Configuration.BosunConfig"/> from
    /// <see cref="Configuration.IHostConfigStore.ConfigChanged"/> (bs-7ck). Posted through the same
    /// serialised command channel as every other entry point on this interface -- callers (e.g.
    /// <see cref="Hosting.StartupOrchestrator"/>, subscribing a synchronous event handler) must not
    /// block on it and must not touch host state themselves; this method is the only path.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The classification (bs-7ck's DESIGN field) is exact, not a guideline:</b> a per-host diff
    /// against the field the host's config actually used to be decides what happens, never "any
    /// change re-arms everything" and never "nothing changes without a restart".
    /// </para>
    /// <list type="bullet">
    /// <item><b>Mount-affecting</b> (<c>mount.drive</c>, <c>mount.remote_path</c>,
    /// <c>mount.vfs_cache_mode</c>, <c>mount.network_mode</c>, <c>hostname</c>, <c>port</c>,
    /// <c>user</c>, <c>identity_file</c>): a live mount no longer matches intent, so it drains and
    /// the normal path remounts it -- never directly, always re-probed first (Invariant I1).</item>
    /// <item><b>Tier change</b> (<c>mount.mode</c>): persistent to on-demand keeps any live mount
    /// and just stops auto-remounting (a user park, if any, stays); on-demand to persistent
    /// clears a user park -- the edit is an explicit "use this drive again" (bs-uzy, ADR-015) -- and
    /// then mounts immediately if idle and reachable, or when it next reaches <c>Ready</c> (if the
    /// user's own unmount is still draining when the edit lands, its completion does not park the
    /// host, bs-uzy.1);
    /// anything to <c>none</c> drains and stops supervising (a park, if any, stays); <c>none</c> to
    /// anything begins supervising from <c>Disabled</c>, exactly as at startup, and so clears a user
    /// park (bs-uzy.1).</item>
    /// <item><b>Scheduling-affecting</b> (<c>probe.interval_seconds</c>, <c>probe.deep_probe</c>,
    /// <c>mount.idle_unmount_seconds</c>): timers re-arm; nothing drains.</item>
    /// <item><b>Cosmetic/session-only</b> (<c>display_name</c>, every <c>session.*</c> field):
    /// untouched. These already flow through their own Terminal-fragment rewrite path.</item>
    /// </list>
    /// <para>
    /// A host present in the new config but not the old one begins supervision exactly as at
    /// startup. A host present in the old config but not the new one drains first if it is
    /// Mounting/Mounted, then stops being supervised entirely -- never left mounted with nothing in
    /// <see cref="GetSnapshot"/> describing it (Invariant I2).
    /// </para>
    /// <para>
    /// Global settings (backoff ladder, probe timeout, <c>failures_before_unmount</c>, mounted probe
    /// intervals) are adopted for FUTURE scheduling only. Nothing here re-arms a timer or resets a
    /// failure counter for a host whose own definition did not change -- a config save must never
    /// look like a successful probe for some other host.
    /// </para>
    /// </remarks>
    Task ConfigChangedAsync(Configuration.BosunConfig newConfig, CancellationToken cancellationToken = default);
}

/// <summary>The seven states of docs/ARCHITECTURE.md §4, one instance per configured host.</summary>
public enum MountState
{
    Disabled,
    Probing,
    Unreachable,
    Ready,
    Mounting,
    Mounted,
    Draining,
}

/// <summary>Read-only point-in-time view of one host's mount state, for
/// <see cref="IMountSupervisor.GetSnapshot"/>.</summary>
public sealed record HostMountSnapshot
{
    public required string HostKey { get; init; }
    public required MountState State { get; init; }
    public string? Drive { get; init; }
    public required bool AdministrativelyEnabled { get; init; }
    public int ConsecutiveMountedFailures { get; init; }

    /// <summary>Consecutive DEEP-probe (<c>vfs/refresh</c>, bs-8cm) failures while <c>Mounted</c>
    /// (bs-2eg / ADR-016) -- a separate signal from <see cref="ConsecutiveMountedFailures"/> (the
    /// shallow/TCP probe's count). See <c>MountSupervisor.HandleMountedDeepProbeDueAsync</c> for
    /// why the two are never combined into one counter.</summary>
    public int ConsecutiveDeepProbeFailures { get; init; }

    public int ConsecutiveIdleFailures { get; init; }
    public DateTimeOffset? LastTransitionUtc { get; init; }
    public string? LastTransitionTrigger { get; init; }

    /// <summary>True if the user explicitly unmounted this host and it has not since been
    /// explicitly remounted, had its mode changed from on-demand to persistent (bs-uzy) or out of
    /// <c>none</c> (bs-uzy.1), or restarted with the app (bs-fix-e5). Any other config reload leaves it set (ADR-015). A
    /// persistent host can be <see cref="MountState.Ready"/> (or cycling through
    /// <see cref="MountState.Unreachable"/>/<see cref="MountState.Probing"/>) with this <c>true</c>
    /// -- that is deliberate parking, not a fault, and the tray UI should render it as such rather
    /// than as an unexplained "why hasn't this remounted" state.</summary>
    public bool UserParked { get; init; }

    /// <summary>
    /// Causal reason ANY host cannot currently mount for a process-wide reason (bs-yvw.1) -- e.g.
    /// "WinFsp is not installed" -- or <see langword="null"/> when mounting is available. Not
    /// about this particular host's own reachability; see <see cref="MountingAvailability"/>.
    /// </summary>
    public string? MountUnavailableReason { get; init; }

    /// <summary>
    /// Which process-wide cause <see cref="MountUnavailableReason"/> describes (bs-yyg), or
    /// <see langword="null"/> when mounting is available. Lets the status derivation tell an
    /// app-level cause (rclone, WinFsp -- shown once in the health banner) from the reason text
    /// itself, which for rclone is the full fault message and must not be repeated on every row.
    /// </summary>
    public MountingUnavailableCause? MountUnavailableCause { get; init; }

    /// <summary>
    /// Consecutive MOUNT-ATTEMPT failures -- a deep probe failing while entering
    /// <see cref="MountState.Mounting"/>, or <c>mount/mount</c> itself failing (bs-ww9.4;
    /// docs/ARCHITECTURE.md §4 "A failed mount attempt is paced too, on its own ladder"). This is
    /// a THIRD, distinct signal from <see cref="ConsecutiveMountedFailures"/> (the shallow probe's
    /// failure count while already <c>Mounted</c>) and <see cref="ConsecutiveIdleFailures"/> (the
    /// idle-probe backoff ladder for a host that will not even answer TCP) -- it counts failures
    /// to reach <c>Mounted</c> AT ALL from a host that answers TCP fine. Before bs-ww9.4 this was
    /// only <c>MountSupervisor.HostRuntime.MountRetryBackoff</c>, private supervisor state: a host
    /// with an expired key, a disabled SFTP subsystem, or a drive letter already claimed by
    /// something else never goes <see cref="MountState.Unreachable"/> (it answers TCP), so it
    /// cycled the retry ladder out to its slowest rung forever with nothing on this snapshot
    /// explaining why. Reset to zero on a successful mount, exactly as
    /// <c>MountSupervisor.HostRuntime.MountRetryBackoff</c> already resets.
    /// </summary>
    public int ConsecutiveMountFailures { get; init; }

    /// <summary>
    /// The reason the most recent mount attempt failed (bs-ww9.4), captured verbatim from the
    /// failure site -- <c>"deep probe failed entering Mounting: {outcome}"</c> or
    /// <c>"mount/mount failed: {ex.Message}"</c>. <see langword="null"/> once
    /// <see cref="ConsecutiveMountFailures"/> is reset to zero by a successful mount, and
    /// <see langword="null"/> if no mount attempt has ever failed for this host.
    /// </summary>
    public string? LastMountFailureReason { get; init; }

    /// <summary>
    /// Set when the most recent mount attempt failed because rclone refused the host's SSH key
    /// (ADR-025, bs-k9x): the key is not in <c>known_hosts</c>, does not match it, or the file does
    /// not exist. <see cref="LastMountFailureReason"/> then holds the user-facing sentence for that
    /// case instead of rclone's raw text. <see langword="null"/> for any other failure, after a
    /// successful mount, and if no mount attempt has failed. Lets the status derivation say "host key"
    /// without matching on the reason text, and keeps it from ever reading as "unreachable": the host
    /// answered and Bosun declined to trust it.
    /// </summary>
    public Rclone.HostKeyFailureKind? LastMountFailureHostKey { get; init; }

    /// <summary>
    /// Set when the most recent mount attempt failed because rclone refused the drive letter: something
    /// else on this PC already holds it (a USB disk, a <c>subst</c> or <c>net use</c> drive; bs-7nc).
    /// <see cref="LastMountFailureReason"/> then holds the user-facing sentence instead of rclone's raw text.
    /// <see langword="false"/> for any other failure, after a successful mount, and if no mount attempt has
    /// failed. Lets the status derivation show that sentence on its own, as for a host-key refusal.
    /// </summary>
    public bool LastMountFailureDriveInUse { get; init; }

    /// <summary>
    /// How many files rclone's VFS reports as having failed to upload (<c>vfs/stats</c>
    /// <c>diskCache.erroredFiles</c>, bs-obf), as of the latest successful poll of this host's mount.
    /// Only ever non-zero for a <see cref="MountState.Mounted"/> on-demand host with
    /// <c>idle_unmount_seconds &gt; 0</c>, the only hosts polled; zero in every other state. The
    /// supervisor does not idle-unmount while this is above zero. Host-specific, so it belongs on
    /// the host's status row, not in the app-wide banner.
    /// </summary>
    public int UploadFailureCount { get; init; }
}

/// <summary>
/// One immutable entry in the bounded in-memory transition history
/// (<see cref="IMountSupervisor.GetTransitionHistory"/>, bs-ww9.2). All six fields are captured
/// verbatim from what <c>MountSupervisor.SetState</c> already computes for its own log line --
/// nothing here is derived or inferred.
/// </summary>
public sealed record MountTransitionEntry
{
    /// <summary>From the supervisor's injected <see cref="TimeProvider"/>, never wall-clock time
    /// directly -- keeps this deterministic under test.</summary>
    public required DateTimeOffset TimestampUtc { get; init; }

    public required string HostKey { get; init; }
    public required MountState From { get; init; }
    public required MountState To { get; init; }

    /// <summary>Human-readable text for logs and balloons. NOT a contract: it may be reworded at
    /// any time, so nothing may classify an entry by matching it -- use <see cref="DrainCause"/>.</summary>
    public required string Trigger { get; init; }

    /// <summary>
    /// Why the drain this entry belongs to was begun (bs-ynb). Non-null exactly on a transition
    /// INTO <see cref="MountState.Draining"/>; <see langword="null"/> on every other transition,
    /// including the <see cref="MountState.Draining"/> -&gt; <see cref="MountState.Disabled"/> entry
    /// that completes the drain.
    /// </summary>
    /// <remarks>
    /// Deliberately not repeated on the completing transition: the cause answers "why did this
    /// drain begin", the Draining entry already says so, and a second copy could disagree with the
    /// first (a host removed from config while already draining has its cause upgraded to
    /// <see cref="Supervisor.DrainCause.ConfigRemoved"/> mid-drain, after the Draining entry was
    /// recorded). A consumer that wants the cause of a completed drain looks back to the host's
    /// preceding Draining entry.
    /// </remarks>
    public DrainCause? DrainCause { get; init; }
}
