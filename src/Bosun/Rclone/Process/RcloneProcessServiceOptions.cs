namespace Bosun.Rclone.Process;

/// <summary>Options for <see cref="RcloneProcessService"/>. Always built explicitly from
/// <c>GlobalConfig</c> by the caller (never read from <c>IHostConfigStore</c> directly by the
/// service itself) so the service stays trivially testable with plain values -- the same
/// separation <c>HostProbe</c> uses (it takes primitives per call, not a config store).</summary>
public sealed record RcloneProcessServiceOptions
{
    /// <summary>Name or path of the rclone executable. "rclone" in production, which
    /// <see cref="RcloneExecutableResolver"/> looks for on PATH and then in the usual install
    /// locations (bs-64k); tests override with a fake launcher instead of a real path.</summary>
    public string ExecutablePath { get; init; } = "rclone";

    /// <summary>Loopback port to bind <c>rclone rcd</c> to. NEVER a non-loopback interface --
    /// even though the rc API now requires Basic auth with a random per-launch credential
    /// (bs-ard; see <see cref="RcloneProcessService.BuildStartInfo"/>), a loopback-only bind
    /// remains the point of defence against anything off-box, and a LAN-reachable bind was never
    /// the design.</summary>
    public required int RcloneRcPort { get; init; }

    /// <summary>Passed as <c>--config</c> so <c>rclone rcd</c> reads/writes the same
    /// <c>rclone.conf</c> <see cref="Rclone.RcloneRemoteProvisioner"/> provisions into.</summary>
    public required string RcloneConfigPath { get; init; }

    /// <summary>How long to wait for <c>core/version</c> to respond after starting the process
    /// before treating the start attempt as failed (<see cref="RcloneProcessFaultKind.HealthCheckFailed"/>).</summary>
    public TimeSpan HealthCheckTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Interval between <c>core/version</c> poll attempts while waiting for health.</summary>
    public TimeSpan HealthCheckPollInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Delay before each restart attempt after an unexpected exit or a failed start
    /// (other than <see cref="RcloneProcessFaultKind.ExecutableNotFound"/>, which does not
    /// retry at all -- see <see cref="RcloneProcessService"/>'s remarks).</summary>
    public TimeSpan RestartDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long <see cref="RcloneProcessService.StopAsync"/> waits for the killed
    /// process to confirm exit before giving up and returning anyway.</summary>
    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long <see cref="RcPortGuard"/> waits for a killed stale rcd to actually exit
    /// before giving up and reporting the port as still held (ADR-020 §2).</summary>
    public TimeSpan StaleKillTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Interval between "has the killed stale rcd exited yet?" checks.</summary>
    public TimeSpan StaleKillPollInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>How often a fault that keeps repeating across start attempts is mentioned again
    /// after the first full report (bs-qcs). The supervise loop retries every
    /// <see cref="RestartDelay"/> forever; without this the same Error is written every attempt.</summary>
    public TimeSpan FaultReminderInterval { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How often a <see cref="RcloneProcessStatus.Healthy"/> rcd is asked whether it still
    /// answers (<c>rc/noopauth</c>; bs-u68d, ADR-020's amendment). The first check comes one full interval
    /// after rcd became healthy, and one full interval after every system resume. Not a config-file key:
    /// it is a default, like the other values here.</summary>
    public TimeSpan LivenessCheckInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long one liveness check may take before it counts as a failure (a timeout is a
    /// failure, not a cancellation). A check that answers inside this time counts as a success however slow.</summary>
    public TimeSpan LivenessCheckTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How many liveness checks in a row must fail before rcd is killed and restarted. One
    /// success resets the count to zero, and so does a system suspend or resume (sleep never counts).</summary>
    public int LivenessFailuresBeforeRestart { get; init; } = 3;
}
