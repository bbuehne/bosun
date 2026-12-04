using Bosun.Configuration;
using Bosun.Probe;

namespace Bosun.Rclone;

/// <summary>
/// Real <see cref="IMountProbeTransport"/> (bs-8cm, ADR-016's 2026-11-22 amendment; it replaces the
/// remote-root lister E3 provided for E4's earlier seam). Both calls address the host's mount by the
/// single fs string <see cref="RcloneRemoteNaming.MountFsFor"/> builds, the same one
/// <c>mount/mount</c> is given.
/// </summary>
/// <remarks>
/// <para>
/// The remote root is no longer listed. It used to be, so the deep probe would also work for a
/// <c>mount.mode = "none"</c> host; but nothing deep-probes such a host, and listing the root was the
/// bug: with a <c>remote_path</c> the root and the mount are two fs strings, so two Fs objects in rcd
/// and two pools of SSH connections, and the probe never used the pool the mount depends on.
/// </para>
/// <para>
/// Assumes <see cref="RcloneRemoteProvisioner"/> has already provisioned the remote for this host. If
/// it has not, the call fails with an rc-level error, which surfaces to <see cref="HostProbe"/> as a
/// normal <see cref="DeepProbeOutcome.Failed"/> -- a failed probe, not a crash.
/// </para>
/// </remarks>
public sealed class MountProbeTransport(IRcloneClient client, IHostConfigStore configStore) : IMountProbeTransport
{
    public async Task ListMountFsAsync(string hostKey, CancellationToken cancellationToken)
    {
        var fs = MountFsOf(hostKey);

        // remote = "" lists the fs root itself, i.e. the mount's own directory (opt.recurse omitted --
        // see RcloneClient.ListAsync). A remote_path that does not exist fails here, before any mount.
        // The result is discarded: the probe only needs to know the call succeeded.
        await client.ListAsync(fs, remote: "", cancellationToken).ConfigureAwait(false);
    }

    public async Task RefreshMountedVfsAsync(string hostKey, CancellationToken cancellationToken)
    {
        var fs = MountFsOf(hostKey);

        await client.RefreshVfsAsync(fs, cancellationToken).ConfigureAwait(false);
    }

    private string MountFsOf(string hostKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(hostKey);

        if (!configStore.Current.Hosts.TryGetValue(hostKey, out var host))
        {
            throw new InvalidOperationException($"Unknown host key '{hostKey}' -- not present in the current config.");
        }

        return RcloneRemoteNaming.MountFsFor(host);
    }
}
