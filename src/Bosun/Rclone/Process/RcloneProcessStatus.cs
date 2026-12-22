namespace Bosun.Rclone.Process;

/// <summary>Lifecycle status of the supervised <c>rclone rcd</c> child process.</summary>
public enum RcloneProcessStatus
{
    /// <summary>Not started yet, or stopped cleanly (host shutdown).</summary>
    Stopped,

    /// <summary>Process launched; waiting for <c>core/version</c> to confirm it is answering.</summary>
    Starting,

    /// <summary>
    /// Running and <c>core/version</c> responded. This is the "reconcile from scratch" signal:
    /// it fires on the very first successful start AND after every restart following an
    /// unexpected death, because a brand-new <c>rclone rcd</c> process never knows about any of
    /// Bosun's intended mounts (<c>mount/listmounts</c> on a fresh process returns empty).
    /// Anything downstream that owns mount state (E5's <c>IMountSupervisor</c>) MUST treat every
    /// transition into this status as "reconcile every host from scratch", not merely "the
    /// process is back" (docs/ARCHITECTURE.md §6, "rclone rcd dies" row; Invariant I2).
    /// </summary>
    Healthy,

    /// <summary>
    /// Not running and not healthy. See <see cref="RcloneProcessFaultKind"/> for why, and
    /// <see cref="RcloneProcessService"/>'s remarks for which fault kinds retry automatically.
    /// </summary>
    Faulted,
}

/// <summary>Why <see cref="RcloneProcessStatus.Faulted"/>. Kept as a typed enum rather than only
/// a message string so callers (and tests) can branch on it without parsing text -- mirrors
/// <c>ShallowProbeOutcome</c>/<c>DeepProbeOutcome</c>'s style in <c>Bosun.Probe</c>.</summary>
public enum RcloneProcessFaultKind
{
    /// <summary>Not faulted (used alongside <see cref="RcloneProcessStatus.Starting"/> and
    /// <see cref="RcloneProcessStatus.Healthy"/>).</summary>
    None,

    /// <summary>
    /// The rclone executable could not be found at all -- not on PATH and not in any of the
    /// usual install locations (<see cref="RcloneExecutableResolver"/>, bs-64k). Per the E3 brief,
    /// this is distinct from <see cref="LaunchFailed"/> ("present but failed to start").
    /// Terminal: <see cref="RcloneProcessService"/> does NOT retry
    /// automatically for this fault kind, because retrying will not fix a missing executable --
    /// see the class remarks.
    /// </summary>
    ExecutableNotFound,

    /// <summary>The executable exists but the process could not be started. Retried automatically.</summary>
    LaunchFailed,

    /// <summary>The process started but never answered <c>core/version</c> successfully within
    /// <see cref="RcloneProcessServiceOptions.HealthCheckTimeout"/> (no response, timeout, or an
    /// HTTP error other than 401). The fault message carries the real cause. Retried automatically.</summary>
    HealthCheckFailed,

    /// <summary>Something on the rc port answered <c>core/version</c> with HTTP 401: it is not
    /// our child, or our child's credential is not the one it holds -- typically an orphaned rcd
    /// from a dead Bosun (bs-o5x). Retried automatically.</summary>
    HealthCheckUnauthorized,

    /// <summary>Our child exited before <c>core/version</c> ever succeeded, usually because it
    /// could not bind the rc port. The message carries the exit code. Distinct from
    /// <see cref="ProcessExitedUnexpectedly"/>, which is an exit AFTER being healthy. Retried automatically.</summary>
    ProcessExitedBeforeHealthy,

    /// <summary>The rc port is held by a process that is not a stale rcd of Bosun's own, so Bosun
    /// declined to kill it (ADR-020 §2). The message names the PID and image path. Retried on
    /// the normal restart delay, because the holder may go away.</summary>
    PortHeldByOtherProcess,

    /// <summary>The process was <see cref="RcloneProcessStatus.Healthy"/> and then exited on its
    /// own (not because <see cref="RcloneProcessService"/> killed it). Retried automatically --
    /// this is "restart on death" (docs/ARCHITECTURE.md §6).</summary>
    ProcessExitedUnexpectedly,

    /// <summary>The process was <see cref="RcloneProcessStatus.Healthy"/>, still running, and stopped
    /// answering <c>rc/noopauth</c>: <see cref="RcloneProcessServiceOptions.LivenessFailuresBeforeRestart"/>
    /// checks in a row failed (bs-u68d, ADR-020's amendment). <see cref="RcloneProcessService"/> killed it
    /// itself and restarts it by the same path a crash takes. Retried automatically.</summary>
    StoppedAnswering,

    /// <summary>An unexpected error (not one of the faults above) ended a pass of the supervision: from the
    /// launcher, the port guard, a status subscriber or the kill (bs-qdry). The error is in the log and the message;
    /// whatever process was running has been stopped. <see cref="RcloneProcessService"/> keeps supervising and
    /// retries after the restart delay. The health banner has no wording of its own for it and says "rclone is
    /// not running" with this message as the detail.</summary>
    SupervisionFailed,
}

public sealed class RcloneProcessStatusChangedEventArgs(
    RcloneProcessStatus status, RcloneProcessFaultKind faultKind, string? detail) : EventArgs
{
    public RcloneProcessStatus Status { get; } = status;
    public RcloneProcessFaultKind FaultKind { get; } = faultKind;

    /// <summary>Actionable detail when <see cref="Status"/> is <see cref="RcloneProcessStatus.Faulted"/>;
    /// <see langword="null"/> otherwise.</summary>
    public string? Detail { get; } = detail;
}
