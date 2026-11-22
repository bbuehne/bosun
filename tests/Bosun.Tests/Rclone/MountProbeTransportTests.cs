using Bosun.Configuration;
using Bosun.Rclone;
using Bosun.Tests.Rclone.Fakes;
using Bosun.Tests.SessionMonitor.Fakes;

namespace Bosun.Tests.Rclone;

/// <summary>
/// Covers <see cref="MountProbeTransport"/> (bs-8cm): both probe calls address the host's mount by
/// the exact fs string <see cref="RcloneRemoteNaming.MountFsFor"/> builds, never the remote root.
/// The pre-mount call is <c>operations/list</c>, the mounted call <c>vfs/refresh</c>.
/// </summary>
public sealed class MountProbeTransportTests
{
    [Theory]
    [InlineData("", "bosun-example-nas:")]
    [InlineData("/home/me", "bosun-example-nas:/home/me")]
    [InlineData("home/me", "bosun-example-nas:home/me")]
    public async Task ListMountFsAsync_lists_the_mounts_own_fs_string_not_the_remote_root(string remotePath, string expectedFs)
    {
        var client = new FakeRcloneClient();
        var transport = new MountProbeTransport(client, StoreWith(Host("example-nas", remotePath)));

        await transport.ListMountFsAsync("example-nas", CancellationToken.None);

        var call = Assert.Single(client.ListCalls);
        Assert.Equal(expectedFs, call.Fs);
        Assert.Equal(string.Empty, call.Remote);
        Assert.Empty(client.RefreshCalls);
    }

    [Theory]
    [InlineData("", "bosun-example-nas:")]
    [InlineData("/home/me", "bosun-example-nas:/home/me")]
    [InlineData("home/me", "bosun-example-nas:home/me")]
    public async Task RefreshMountedVfsAsync_refreshes_the_mounts_own_fs_string_and_does_not_list(string remotePath, string expectedFs)
    {
        var client = new FakeRcloneClient();
        var transport = new MountProbeTransport(client, StoreWith(Host("example-nas", remotePath)));

        await transport.RefreshMountedVfsAsync("example-nas", CancellationToken.None);

        Assert.Equal([expectedFs], client.RefreshCalls);
        Assert.Empty(client.ListCalls);
    }

    [Fact]
    public async Task A_host_with_no_remote_path_has_no_mount_to_probe_and_is_an_error_not_a_root_listing()
    {
        // mount.mode = "none": no mount fs string exists. The old root listing would have "worked" here;
        // a probe that quietly fell back to the root would be probing a pool the mount does not use.
        var client = new FakeRcloneClient();
        var transport = new MountProbeTransport(client, StoreWith(Host("example-jump", remotePath: null)));

        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.ListMountFsAsync("example-jump", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.RefreshMountedVfsAsync("example-jump", CancellationToken.None));

        Assert.Empty(client.ListCalls);
        Assert.Empty(client.RefreshCalls);
    }

    [Fact]
    public async Task Both_calls_throw_for_an_unknown_host_key()
    {
        var client = new FakeRcloneClient();
        var transport = new MountProbeTransport(client, StoreWith(Host("example-nas")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.ListMountFsAsync("no-such-host", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.RefreshMountedVfsAsync("no-such-host", CancellationToken.None));
    }

    [Fact]
    public async Task ListMountFsAsync_propagates_the_rc_failure_so_HostProbe_classifies_it_as_a_normal_deep_probe_failure()
    {
        var client = new FakeRcloneClient();
        client.ListThrows(new RcloneRcException("operations/list", 500, "remote 'bosun-example-nas' not found -- not yet provisioned"));
        var transport = new MountProbeTransport(client, StoreWith(Host("example-nas")));

        await Assert.ThrowsAsync<RcloneRcException>(() => transport.ListMountFsAsync("example-nas", CancellationToken.None));
    }

    [Fact]
    public async Task RefreshMountedVfsAsync_propagates_the_rc_failure()
    {
        var client = new FakeRcloneClient();
        client.RefreshThrows(new RcloneRcException("vfs/refresh", 500, "no VFS found with name \"bosun-example-nas:/srv/share\""));
        var transport = new MountProbeTransport(client, StoreWith(Host("example-nas")));

        await Assert.ThrowsAsync<RcloneRcException>(() => transport.RefreshMountedVfsAsync("example-nas", CancellationToken.None));
    }

    private static FakeHostConfigStore StoreWith(HostConfig host) => new(new BosunConfig
    {
        Global = new GlobalConfig(),
        Hosts = new Dictionary<string, HostConfig> { [host.Key] = host },
    });

    private static HostConfig Host(string key, string? remotePath = "/srv/share") => new()
    {
        Key = key,
        DisplayName = $"Display {key}",
        Hostname = $"{key}.example.internal",
        Port = 22,
        User = "someuser",
        IdentityFile = "~/.ssh/id_ed25519",
        Mount = new MountConfig { Mode = remotePath is null ? MountMode.None : MountMode.Persistent, Drive = remotePath is null ? null : "N:", RemotePath = remotePath },
        Session = new SessionConfig { Autostart = false, Reconnect = true, Tmux = false, TabColor = "#2D5F3F", ColorScheme = "Campbell" },
        Probe = new ProbeConfig { IntervalSeconds = 0, DeepProbe = true },
    };
}
