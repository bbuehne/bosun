using System.Net;
using System.Text.Json;
using Bosun.Configuration;
using Bosun.Probe;
using Bosun.Rclone;
using Bosun.Supervisor;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.Probe.Fakes;
using Bosun.Tests.Rclone.Fakes;
using Bosun.Tests.SessionMonitor.Fakes;
using Bosun.Tests.Supervisor.Fakes;
using Bosun.Tests.Supervisor.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bosun.Tests.Supervisor;

/// <summary>
/// bs-8cm / ADR-016's 2026-11-22 amendment: the deep probe goes through the mount's own connections.
/// Before a mount, <c>operations/list</c> on the mount's exact fs string (so a missing
/// <c>remote_path</c> fails it); once <c>Mounted</c>, <c>vfs/refresh</c> on that same string, root only,
/// non-recursive. Neither touches the drive letter. The counters, cadence, thresholds and transitions
/// are ADR-016's and ADR-017's, unchanged.
/// </summary>
/// <remarks>
/// Most tests here run the REAL <see cref="HostProbe"/> and <see cref="MountProbeTransport"/> under the
/// real <see cref="MountSupervisor"/>, so what is pinned is what reaches rcd, not what a fake probe was
/// told. The rc client under the transport is either the supervisor's own fake
/// (<see cref="Chain.OverFakeClient"/>), or the real <see cref="RcloneClient"/> over
/// <see cref="FakeHttpMessageHandler"/> (<see cref="Chain.OverHttp"/>), which is how an error INSIDE a
/// 200 <c>vfs/refresh</c> body reaches the supervisor. No real HTTP, process or clock.
/// </remarks>
public sealed class MountedProbeChannelTests
{
    private const string Key = "nas";
    private const string Drive = "Q:";
    private const string RemotePath = "/srv/share"; // HostFixtures' default
    private const string MountFs = "bosun-nas:/srv/share";
    private const string OkBody = """{"result":{"":"OK"}}""";
    private static readonly TimeSpan DeepInterval = TimeSpan.FromSeconds(100);

    // ------------------------------------------------------------------------------------------
    // One fs string
    // ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("", "bosun-nas:")]
    [InlineData("/home/me", "bosun-nas:/home/me")]
    [InlineData("home/me", "bosun-nas:home/me")]
    public async Task Mount_pre_mount_probe_and_mounted_probe_all_use_the_same_fs_string(string remotePath, string expected)
    {
        var chain = Chain.OverHttp(remotePath);
        await chain.MountAsync();

        chain.Http!.EnqueueJson(HttpStatusCode.OK, OkBody);
        await chain.AdvanceAsync(DeepInterval);

        var mountFs = Assert.Single(chain.Rclone.MountCalls).Fs;
        var preMountFs = FsOf(Assert.Single(chain.Http.Requests, r => r.Endpoint == "operations/list"));
        var mountedFs = FsOf(Assert.Single(chain.Http.Requests, r => r.Endpoint == "vfs/refresh"));

        Assert.Equal(expected, mountFs);
        Assert.Equal(expected, preMountFs);
        Assert.Equal(expected, mountedFs);
        Assert.Equal(expected, RcloneRemoteNaming.MountFsFor(chain.Host));
    }

    // ------------------------------------------------------------------------------------------
    // The pre-mount probe
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_pre_mount_probe_lists_the_mounts_exact_fs_string_not_the_remote_root()
    {
        var chain = Chain.OverHttp();

        await chain.MountAsync();

        var list = Assert.Single(chain.Http!.Requests, r => r.Endpoint == "operations/list");
        using var body = JsonDocument.Parse(list.Body);
        Assert.Equal(MountFs, body.RootElement.GetProperty("fs").GetString());
        Assert.Equal(string.Empty, body.RootElement.GetProperty("remote").GetString());
        Assert.DoesNotContain(chain.Http.Requests, r => r.Endpoint == "operations/list" && FsOf(r) == "bosun-nas:");
        Assert.Equal(MountState.Mounted, chain.Snapshot().State);
    }

    [Fact]
    public async Task A_pre_mount_listing_failure_means_no_mount_and_never_Mounted()
    {
        var chain = Chain.OverHttp();
        chain.Http!.EnqueueJson(HttpStatusCode.InternalServerError, """{"error":"couldn't connect SSH: dial tcp: i/o timeout","status":500}""");

        await chain.MountAsync();

        Assert.Empty(chain.Rclone.MountCalls);
        var snapshot = chain.Snapshot();
        Assert.NotEqual(MountState.Mounted, snapshot.State);
        Assert.NotEqual(MountState.Mounting, snapshot.State);
        Assert.Equal(1, snapshot.ConsecutiveMountFailures);
        Assert.Contains("i/o timeout", snapshot.LastMountFailureReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_remote_path_that_does_not_exist_fails_the_pre_mount_probe_and_the_reason_says_so()
    {
        // rcd answers 404 {"error": "directory not found"} for a missing directory (rclone fs/rc/params.go
        // Error maps fs.ErrorDirNotFound to 404; fs/fs.go gives the text). Listing the remote root used to
        // pass here and send the failure to mount/mount.
        var chain = Chain.OverHttp();
        chain.Http!.EnqueueJson(HttpStatusCode.NotFound, """{"error":"directory not found","status":404}""");

        await chain.MountAsync();

        Assert.Empty(chain.Rclone.MountCalls);
        var snapshot = chain.Snapshot();
        Assert.NotEqual(MountState.Mounted, snapshot.State);
        Assert.Equal(1, snapshot.ConsecutiveMountFailures);
        Assert.Equal(
            "remote path '/srv/share' (mount.remote_path) was not found on the host", snapshot.LastMountFailureReason);
    }

    // ------------------------------------------------------------------------------------------
    // The mounted probe
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_mounted_deep_probe_refreshes_the_mounts_vfs_non_recursively_and_does_not_list_the_remote_root()
    {
        var chain = Chain.OverHttp();
        await chain.MountAsync();
        var listsAtMount = chain.Http!.Requests.Count(r => r.Endpoint == "operations/list");
        chain.Http.EnqueueJson(HttpStatusCode.OK, OkBody);

        await chain.AdvanceAsync(DeepInterval);

        var refresh = Assert.Single(chain.Http.Requests, r => r.Endpoint == "vfs/refresh");
        using var body = JsonDocument.Parse(refresh.Body);
        var property = Assert.Single(body.RootElement.EnumerateObject()); // fs, and nothing else
        Assert.Equal("fs", property.Name);
        Assert.Equal(MountFs, property.Value.GetString());
        Assert.DoesNotContain("recursive", refresh.Body, StringComparison.Ordinal);
        // Nothing listed through any other fs string after the mount.
        Assert.Equal(listsAtMount, chain.Http.Requests.Count(r => r.Endpoint == "operations/list"));
        Assert.DoesNotContain(chain.Http.Requests, r => r.Endpoint == "operations/list" && FsOf(r) == "bosun-nas:");
        Assert.Equal(MountState.Mounted, chain.Snapshot().State);
        Assert.Equal(0, chain.Snapshot().ConsecutiveDeepProbeFailures);
    }

    [Theory]
    [InlineData("error inside a 200 body")]
    [InlineData("HTTP 500")]
    [InlineData("no VFS found")]
    public async Task A_failing_vfs_refresh_is_a_deep_failure_and_two_in_a_row_unmount_through_the_existing_path(string kind)
    {
        var chain = Chain.OverHttp();
        await chain.MountAsync();

        var (status, replyBody) = ReplyFor(kind);
        chain.Http!.EnqueueJson(status, replyBody);
        chain.Http.Requests.Clear();
        await chain.AdvanceAsync(DeepInterval);

        Assert.Equal(1, chain.Snapshot().ConsecutiveDeepProbeFailures);
        Assert.Equal(MountState.Mounted, chain.Snapshot().State);
        Assert.Empty(chain.Rclone.UnmountCalls);

        chain.Http.EnqueueJson(status, replyBody);
        await chain.AdvanceAsync(DeepInterval);

        Assert.Equal(1, chain.Rclone.UnmountCallCountFor(Drive));
        Assert.NotEqual(MountState.Mounted, chain.Snapshot().State);
        Assert.Equal(2, chain.Http.Requests.Count(r => r.Endpoint == "vfs/refresh"));
    }

    [Fact]
    public async Task A_vfs_refresh_error_inside_a_200_body_is_not_mistaken_for_success()
    {
        var chain = Chain.OverHttp();
        await chain.MountAsync();

        chain.Http!.EnqueueJson(HttpStatusCode.OK, """{"result":{"":"couldn't list files: connection lost"}}""");
        await chain.AdvanceAsync(DeepInterval);

        Assert.Equal(1, chain.Snapshot().ConsecutiveDeepProbeFailures);
    }

    [Fact]
    public async Task A_vfs_refresh_success_resets_the_deep_failure_counter_exactly_as_before()
    {
        var chain = Chain.OverHttp();
        await chain.MountAsync();

        chain.Http!.EnqueueJson(HttpStatusCode.OK, """{"result":{"":"connection lost"}}""");
        await chain.AdvanceAsync(DeepInterval);
        Assert.Equal(1, chain.Snapshot().ConsecutiveDeepProbeFailures);

        chain.Http.EnqueueJson(HttpStatusCode.OK, OkBody);
        await chain.AdvanceAsync(DeepInterval);
        Assert.Equal(0, chain.Snapshot().ConsecutiveDeepProbeFailures);

        // The streak starts again from one, not two: still mounted after the next failure.
        chain.Http.EnqueueJson(HttpStatusCode.OK, """{"result":{"":"connection lost"}}""");
        await chain.AdvanceAsync(DeepInterval);
        Assert.Equal(1, chain.Snapshot().ConsecutiveDeepProbeFailures);
        Assert.Equal(MountState.Mounted, chain.Snapshot().State);
        Assert.Empty(chain.Rclone.UnmountCalls);
    }

    [Fact]
    public async Task A_vfs_refresh_that_throws_counts_as_a_deep_failure_and_two_unmount()
    {
        var chain = Chain.OverFakeClient();
        await chain.MountAsync();
        chain.Rclone.MakeVfsRefreshThrow(new HttpRequestException("Connection refused"));

        await chain.AdvanceAsync(DeepInterval);
        Assert.Equal(1, chain.Snapshot().ConsecutiveDeepProbeFailures);
        Assert.Equal(MountState.Mounted, chain.Snapshot().State);

        await chain.AdvanceAsync(DeepInterval);

        Assert.Equal(1, chain.Rclone.UnmountCallCountFor(Drive));
        Assert.NotEqual(MountState.Mounted, chain.Snapshot().State);
        Assert.Equal([MountFs, MountFs], chain.Rclone.VfsRefreshFsArguments);
    }

    [Fact]
    public async Task A_vfs_refresh_that_hangs_is_cut_off_at_the_probe_timeout_and_counts_as_a_deep_failure()
    {
        var chain = Chain.OverFakeClient();
        await chain.MountAsync();

        // The probe timeout (global.probe_timeout_seconds = 5) bounds the call; the supervisor's channel
        // is held for no longer than that, then the failure is counted.
        chain.Rclone.HangVfsCalls = true;
        var callsBefore = chain.Rclone.VfsCallTotal;
        chain.Time.Advance(DeepInterval);
        var drain = chain.Supervisor.DrainAsync();
        // A bound on the wait, so a probe that never makes the call fails the test rather than hanging it.
        await chain.Rclone.WaitForVfsCallAsync(callsBefore + 1).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(drain.IsCompleted, "the hung vfs/refresh should be holding the channel");

        chain.Time.Advance(TimeSpan.FromSeconds(4));
        Assert.False(drain.IsCompleted);

        chain.Time.Advance(TimeSpan.FromSeconds(1));
        await drain;

        Assert.Equal(1, chain.Snapshot().ConsecutiveDeepProbeFailures);
        Assert.Equal(MountState.Mounted, chain.Snapshot().State);
    }

    // ------------------------------------------------------------------------------------------
    // After a transition (ADR-017): a forced probe of a Mounted host is the mounted probe
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_forced_deep_probe_after_a_resume_is_the_mounted_probe_and_one_failure_drains()
    {
        var chain = Chain.OverFakeClient();
        await chain.MountAsync();
        var listsAtMount = chain.Rclone.ListFsArguments.Count;

        await chain.RunAsync(() => chain.Supervisor.ResumeAsync());

        Assert.Equal([MountFs], chain.Rclone.VfsRefreshFsArguments);
        Assert.Equal(listsAtMount, chain.Rclone.ListFsArguments.Count); // no operations/list after the mount
        Assert.Equal(MountState.Mounted, chain.Snapshot().State);

        chain.Rclone.MakeVfsRefreshThrow(new HttpRequestException("Connection refused"));
        await chain.RunAsync(() => chain.Supervisor.ResumeAsync());

        // ADR-017: one forced failure is conclusive once rcd has answered core/version.
        Assert.Equal(1, chain.Rclone.UnmountCallCountFor(Drive));
        Assert.NotEqual(MountState.Mounted, chain.Snapshot().State);
    }

    [Fact]
    public async Task The_forced_deep_probe_after_a_network_change_is_the_mounted_probe()
    {
        var chain = Chain.OverFakeClient();
        await chain.MountAsync();
        var listsAtMount = chain.Rclone.ListFsArguments.Count;

        await chain.RunAsync(() => chain.Supervisor.NetworkChangedAsync());

        Assert.Equal([MountFs], chain.Rclone.VfsRefreshFsArguments);
        Assert.Equal(listsAtMount, chain.Rclone.ListFsArguments.Count);
        Assert.Equal(MountState.Mounted, chain.Snapshot().State);
    }

    // ------------------------------------------------------------------------------------------
    // Which IProbe method each site calls (fake probe)
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Only_the_pre_mount_site_calls_ProbeDeepAsync_and_the_recurring_and_forced_probes_call_ProbeMountedAsync()
    {
        var host = HostFixtures.OnDemand(Key, drive: Drive);
        var global = HostFixtures.Global(mountedProbeIntervalSeconds: 3600, mountedDeepProbeIntervalSeconds: 100);
        var harness = new SupervisorHarness(HostFixtures.Build(global, host));
        await harness.StartAsync();

        await harness.RunAsync(() => harness.Supervisor.RequestMountAsync(Key));
        Assert.Equal([Key], harness.Probe.PreMountProbeCalls);
        Assert.Empty(harness.Probe.MountedProbeCalls);

        await harness.AdvanceAsync(TimeSpan.FromSeconds(100)); // the recurring deep probe
        Assert.Equal([Key], harness.Probe.MountedProbeCalls);

        await harness.RunAsync(() => harness.Supervisor.ResumeAsync());
        await harness.RunAsync(() => harness.Supervisor.NetworkChangedAsync());
        Assert.Equal([Key, Key, Key], harness.Probe.MountedProbeCalls);
        Assert.Equal([Key], harness.Probe.PreMountProbeCalls); // never again on a mounted host
    }

    // ------------------------------------------------------------------------------------------

    private static string? FsOf(RecordedRequest request)
    {
        using var body = JsonDocument.Parse(request.Body);
        return body.RootElement.GetProperty("fs").GetString();
    }

    private static (HttpStatusCode Status, string Body) ReplyFor(string kind) => kind switch
    {
        "error inside a 200 body" => (HttpStatusCode.OK, """{"result":{"":"couldn't list files: connection lost"}}"""),
        "HTTP 500" => (HttpStatusCode.InternalServerError, """{"error":"couldn't connect SSH: i/o timeout","status":500}"""),
        _ => (HttpStatusCode.InternalServerError, """{"error":"no VFS found with name \"bosun-nas:/srv/share\"","status":500}"""),
    };

    /// <summary>A real <see cref="MountSupervisor"/> over a real <see cref="HostProbe"/> and
    /// <see cref="MountProbeTransport"/>.</summary>
    private sealed class Chain
    {
        public required FakeTimeProvider Time { get; init; }
        public required FakeRcloneMountClient Rclone { get; init; }
        public required MountSupervisor Supervisor { get; init; }
        public required HostConfig Host { get; init; }

        /// <summary>The HTTP seam under the transport; null for <see cref="OverFakeClient"/>.</summary>
        public FakeHttpMessageHandler? Http { get; init; }

        /// <summary>The transport talks to the real <see cref="RcloneClient"/>, over a fake HTTP handler.</summary>
        public static Chain OverHttp(string remotePath = RemotePath) => Build(remotePath, http: true);

        /// <summary>The transport shares the supervisor's own fake rc client.</summary>
        public static Chain OverFakeClient(string remotePath = RemotePath) => Build(remotePath, http: false);

        private static Chain Build(string remotePath, bool http)
        {
            var host = HostFixtures.OnDemand(Key, drive: Drive);
            host = host with { Mount = host.Mount with { RemotePath = remotePath } };
            // The shallow mounted probe is parked far away so only the deep cadence acts in these tests.
            var global = HostFixtures.Global(mountedProbeIntervalSeconds: 3600, mountedDeepProbeIntervalSeconds: 100);
            var store = new FakeHostConfigStore(HostFixtures.Build(global, host));
            var time = new FakeTimeProvider();
            var rclone = new FakeRcloneMountClient();
            var tcp = new FakeTcpProbeTransport();
            tcp.SucceedsImmediately();

            FakeHttpMessageHandler? handler = null;
            IRcloneClient transportClient = rclone;
            if (http)
            {
                handler = new FakeHttpMessageHandler();
                var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:5572/") };
                transportClient = new RcloneClient(httpClient, new RcloneRcCredential("bosun-test-user", "bosun-test-pass"), time);
            }

            var probe = new HostProbe(tcp, new MountProbeTransport(transportClient, store), time, NullLogger<HostProbe>.Instance);
            var supervisor = new MountSupervisor(store, rclone, probe, new FakeDriveTypeReader(), time, NullLogger<MountSupervisor>.Instance);
            return new Chain { Time = time, Rclone = rclone, Supervisor = supervisor, Host = host, Http = handler };
        }

        public async Task RunAsync(Func<Task> operation)
        {
            var task = operation();
            await Supervisor.DrainAsync();
            await task;
        }

        /// <summary>Starts the supervisor and asks for the on-demand mount. Leaves the host
        /// <c>Mounted</c> unless the pre-mount probe or the mount fails.</summary>
        public async Task MountAsync()
        {
            await RunAsync(() => Supervisor.StartAsync());
            await RunAsync(() => Supervisor.RequestMountAsync(Key));
        }

        public async Task AdvanceAsync(TimeSpan delta)
        {
            Time.Advance(delta);
            await Supervisor.DrainAsync();
        }

        public HostMountSnapshot Snapshot() => Supervisor.GetSnapshot().Single(h => h.HostKey == Key);
    }
}
