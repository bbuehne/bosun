using Bosun.Rclone;

namespace Bosun.Tests.Rclone.Fakes;

/// <summary>
/// Scriptable <see cref="IRcloneClient"/> for testing components that depend on it
/// (<see cref="RcloneRemoteProvisioner"/>, <see cref="RemoteRootLister"/>,
/// <see cref="Bosun.Rclone.Process.RcloneProcessService"/>) without a real rc HTTP call
/// (CLAUDE.md worktree-safety rules). Every call is recorded so tests can assert on what was
/// actually sent, not just the observable outcome.
/// </summary>
internal sealed class FakeRcloneClient : IRcloneClient
{
    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _configs = new(StringComparer.Ordinal);
    private readonly Queue<Func<Task<RcloneVersionInfo>>> _versionScript = new();

    // bs-yvw.1: ListMountsAsync used to always return empty regardless of prior MountAsync/
    // UnmountAsync calls, unlike the other IRcloneClient doubles in this suite
    // (FakeRcloneMountClient, RcloneDouble), which correctly maintain an in-memory table. That
    // mismatch was latent (nothing previously called ListMountsAsync after a real MountAsync in a
    // test using this fake) until a StartupOrchestrator test exercised MountSupervisor's
    // reconciliation right after a real mount: ListMountsAsync's stale "nothing is mounted"
    // answer looked exactly like out-of-band drift, and MountSupervisor correctly (if
    // unexpectedly, for the test) drained and re-mounted. Fixed to genuinely reflect state, same
    // as the real rc API would.
    private readonly List<RcloneMountInfo> _mounts = [];

    // bs-u68d: rc/noopauth is RcloneProcessService's liveness check. Scripted like core/version; an
    // empty script means "rcd answered". The script is taken under a lock (the supervise loop calls this
    // from a pool thread) and run outside it.
    private readonly object _noopAuthGate = new();
    private readonly Queue<Func<CancellationToken, Task>> _noopAuthScript = new();

    public List<string> GetVersionCalls { get; } = [];

    public int NoopAuthCallCount { get; private set; }
    public List<(string RemoteName, string Type, IReadOnlyDictionary<string, string> Parameters)> CreateConfigCalls { get; } = [];
    public List<string> GetConfigCalls { get; } = [];
    public List<RcloneMountRequest> MountCalls { get; } = [];
    public List<string> UnmountCalls { get; } = [];
    public List<(string Fs, string Remote)> ListCalls { get; } = [];

    /// <summary>Seeds a config as if <see cref="CreateConfigAsync"/> had already been called with
    /// it -- lets provisioner tests set up an "already correct" or "stale" starting state.</summary>
    public void SeedConfig(string remoteName, IReadOnlyDictionary<string, string> parameters) =>
        _configs[remoteName] = parameters;

    public void EnqueueVersion(RcloneVersionInfo version) => _versionScript.Enqueue(() => Task.FromResult(version));

    public void EnqueueVersionFailure(Exception exception) => _versionScript.Enqueue(() => Task.FromException<RcloneVersionInfo>(exception));

    /// <summary>Scripts one GetVersionAsync call with arbitrary behaviour (e.g. a side effect such as
    /// simulating the child process exiting, then a failure).</summary>
    public void EnqueueVersionScript(Func<Task<RcloneVersionInfo>> script) => _versionScript.Enqueue(script);

    /// <summary>Scripts the next <see cref="NoopAuthAsync"/> call: it fails with <paramref name="exception"/>.</summary>
    public void EnqueueNoopAuthFailure(Exception exception) =>
        EnqueueNoopAuthScript(_ => Task.FromException(exception));

    /// <summary>Scripts the next <see cref="NoopAuthAsync"/> call with arbitrary behaviour -- e.g. one that
    /// only completes when a test says so, or only when the token it was given is cancelled.</summary>
    public void EnqueueNoopAuthScript(Func<CancellationToken, Task> script)
    {
        lock (_noopAuthGate)
        {
            _noopAuthScript.Enqueue(script);
        }
    }

    public Task NoopAuthAsync(CancellationToken cancellationToken)
    {
        Func<CancellationToken, Task>? next;
        lock (_noopAuthGate)
        {
            NoopAuthCallCount++;
            _noopAuthScript.TryDequeue(out next);
        }

        return next is null ? Task.CompletedTask : next(cancellationToken);
    }

    public Task<RcloneVersionInfo> GetVersionAsync(CancellationToken cancellationToken)
    {
        GetVersionCalls.Add("core/version");
        return _versionScript.TryDequeue(out var next) ? next() : Task.FromResult(new RcloneVersionInfo { Version = "v1.71.2" });
    }

    public Task CreateConfigAsync(
        string remoteName, string type, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken)
    {
        CreateConfigCalls.Add((remoteName, type, parameters));
        _configs[remoteName] = parameters;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, string>?> GetConfigAsync(string remoteName, CancellationToken cancellationToken)
    {
        GetConfigCalls.Add(remoteName);
        return Task.FromResult(_configs.TryGetValue(remoteName, out var value) ? value : null);
    }

    public Task<RcloneMountResult> MountAsync(RcloneMountRequest request, CancellationToken cancellationToken)
    {
        MountCalls.Add(request);
        _mounts.RemoveAll(m => string.Equals(m.MountPoint, request.MountPoint, StringComparison.OrdinalIgnoreCase));
        _mounts.Add(new RcloneMountInfo { Fs = request.Fs, MountPoint = request.MountPoint, MountedOn = DateTimeOffset.UnixEpoch });
        return Task.FromResult(new RcloneMountResult { MountPoint = request.MountPoint });
    }

    public Task UnmountAsync(string mountPoint, CancellationToken cancellationToken)
    {
        UnmountCalls.Add(mountPoint);
        _mounts.RemoveAll(m => string.Equals(m.MountPoint, mountPoint, StringComparison.OrdinalIgnoreCase));
        return Task.CompletedTask;
    }

    /// <summary>Puts a mount in rcd's table without a mount call, for a test that only reads the table.</summary>
    public void SeedMount(RcloneMountInfo mount) => _mounts.Add(mount);

    /// <summary>When set, ListMountsAsync fails with this.</summary>
    public Exception? ListMountsThrows { get; set; }

    public int ListMountsCalls { get; private set; }

    public Task<IReadOnlyList<RcloneMountInfo>> ListMountsAsync(CancellationToken cancellationToken)
    {
        ListMountsCalls++;
        return ListMountsThrows is { } ex
            ? Task.FromException<IReadOnlyList<RcloneMountInfo>>(ex)
            : Task.FromResult<IReadOnlyList<RcloneMountInfo>>(_mounts.ToList());
    }

    public Task<IReadOnlyList<string>> ListVfsAsync(CancellationToken cancellationToken) =>
        Task.FromResult(IdleVfs.NamesFor(_mounts));

    public Task<RcloneVfsStats> GetVfsStatsAsync(string fs, CancellationToken cancellationToken) =>
        Task.FromResult(IdleVfs.Stats());

    public Task<IReadOnlyList<RcloneVfsQueueItem>> GetVfsQueueAsync(string fs, CancellationToken cancellationToken) =>
        Task.FromResult(IdleVfs.EmptyQueue);

    private Exception? _listThrows;

    public void ListThrows(Exception exception) => _listThrows = exception;

    public Task<IReadOnlyList<RcloneListItem>> ListAsync(string fs, string remote, CancellationToken cancellationToken)
    {
        ListCalls.Add((fs, remote));
        if (_listThrows is not null)
        {
            return Task.FromException<IReadOnlyList<RcloneListItem>>(_listThrows);
        }

        return Task.FromResult<IReadOnlyList<RcloneListItem>>([]);
    }
}
