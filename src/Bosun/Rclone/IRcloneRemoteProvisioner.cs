using Bosun.Configuration;

namespace Bosun.Rclone;

/// <summary>
/// Ensures an rclone remote exists (and is correctly configured) for a configured host (bs-e26,
/// WORK-BREAKDOWN E3: "Ensure an sftp remote exists per configured host, derived from config").
/// Provisioning runs for every host, not only mounting ones -- <see cref="Probe.HostProbe"/>'s
/// deep probe needs a remote too, and a host can have <c>deep_probe = true</c> while
/// <c>mount.mode = "none"</c>.
/// </summary>
/// <remarks>
/// <b>Who calls it.</b> This interface only writes remotes; WHEN it runs is not decided here.
/// <c>RemoteProvisioningCoordinator</c> (Hosting) is the one caller: startup, an rclone recovery,
/// a config change, a resume and its retry timer all come through it (ADR-012's amendment of
/// 2026-12-21).
/// </remarks>
public interface IRcloneRemoteProvisioner
{
    /// <summary>
    /// Ensures the rclone remote for <paramref name="host"/> exists with the correct
    /// <c>host</c>/<c>port</c>/<c>user</c>/<c>key_file</c>/<c>known_hosts_file</c> parameters
    /// (the last makes rclone verify the host's SSH key, ADR-025), creating or correcting it
    /// if necessary. Idempotent and safe to call repeatedly.
    /// </summary>
    Task EnsureRemoteAsync(HostConfig host, CancellationToken cancellationToken);

    /// <summary>Calls <see cref="EnsureRemoteAsync"/> for every host in <paramref name="config"/>.</summary>
    Task EnsureAllRemotesAsync(BosunConfig config, CancellationToken cancellationToken);
}
