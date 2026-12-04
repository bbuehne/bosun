namespace Bosun.Probe;

/// <summary>
/// The two rclone-facing operations the deep probes need, both addressed by the mount's own fs string
/// (<see cref="Rclone.RcloneRemoteNaming.MountFsFor"/>), never by the remote root (bs-8cm, ADR-016's
/// 2026-11-22 amendment). Defined here, in E4, as an interface only: <see cref="Rclone.MountProbeTransport"/>
/// implements it over <c>IRcloneClient</c>, and E4 does not depend on E3 (docs/WORK-BREAKDOWN.md).
/// </summary>
/// <remarks>
/// Deliberately narrow: nothing about rclone's <c>config/*</c>, <c>mount/*</c>, or
/// <c>core/version</c> endpoints belongs here, only the two calls <see cref="HostProbe"/> actually
/// needs. A wider seam would produce a wider fake and a false sense of integration coverage. Both
/// methods take the host key and leave the fs string to the implementation, which is what keeps it
/// from drifting from the one <c>mount/mount</c> was given.
/// </remarks>
public interface IMountProbeTransport
{
    /// <summary>
    /// The <b>pre-mount</b> check: lists the mount's exact fs string (<c>bosun-&lt;key&gt;:&lt;remote_path&gt;</c>)
    /// with <c>operations/list</c>, depth 1. A new login to the host, which is what a mount that has not
    /// happened yet needs proving, and it fails when <c>remote_path</c> does not exist. Completes on
    /// success; throws on any failure (auth, transport, an error rclone reports in the response) so
    /// <see cref="HostProbe"/> can classify it the same way it classifies shallow-probe failures.
    /// </summary>
    Task ListMountFsAsync(string hostKey, CancellationToken cancellationToken);

    /// <summary>
    /// The <b>mounted</b> check: <c>vfs/refresh</c> of the root directory of the VFS the mount is
    /// serving, so the read goes through the mount's own <c>Fs</c> and its own pool of SSH connections
    /// (a probe through any other fs string would use a different pool and could succeed while the
    /// mount's own connections are dead). Completes on success; throws on any failure, including an
    /// error rcd reports inside an HTTP 200 body.
    /// </summary>
    Task RefreshMountedVfsAsync(string hostKey, CancellationToken cancellationToken);
}
