using Bosun.Rclone;
using Bosun.Tests.Rclone.Fakes;

namespace Bosun.Tests.Supervisor.Fakes;

/// <summary>
/// Scriptable <see cref="IRcloneClient"/> for <c>MountSupervisor</c> tests, focused on the three
/// calls only <c>IMountSupervisor</c> is allowed to make (<see cref="MountAsync"/>,
/// <see cref="UnmountAsync"/>, <see cref="ListMountsAsync"/>) plus the ones the state machine
/// depends on for correctness proofs. Maintains an in-memory mount table so
/// <see cref="ListMountsAsync"/> genuinely reflects prior <see cref="MountAsync"/>/
/// <see cref="UnmountAsync"/> calls -- this is what lets tests prove
/// <c>AttemptDrainStepAsync</c>'s "verify against listmounts, never assume" behaviour rather than
/// just trusting the unmount call's own return.
/// </summary>
internal sealed class FakeRcloneMountClient : IRcloneClient
{
    private readonly List<RcloneMountInfo> mounts = [];
    private readonly Dictionary<string, Exception> mountFailures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> unmountCallCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> confirmUnmountAfterCall = new(StringComparer.OrdinalIgnoreCase);
    private Exception? listMountsThrowsOnce;
    private Exception? listMountsThrows;
    private Exception? unmountThrows;
    private Exception? listThrows;
    private Exception? getVersionThrowsOnce;

    public List<RcloneMountRequest> MountCalls { get; } = [];
    public List<string> UnmountCalls { get; } = [];
    public int ListMountsCallCount { get; private set; }
    public int GetVersionCallCount { get; private set; }

    /// <summary>Seeds the fake as if a mount already existed before the test started -- for
    /// startup adopt-or-clear and reconciliation-drift tests.</summary>
    public void SeedExistingMount(string mountPoint, string fs) =>
        mounts.Add(new RcloneMountInfo { Fs = fs, MountPoint = mountPoint, MountedOn = DateTimeOffset.UnixEpoch });

    /// <summary>Removes a mount from the fake's table without going through
    /// <see cref="UnmountAsync"/> -- simulates rclone silently losing a mount out from under
    /// Bosun, for reconciliation-drift tests.</summary>
    public void SimulateMountLost(string mountPoint) =>
        mounts.RemoveAll(m => string.Equals(m.MountPoint, mountPoint, StringComparison.OrdinalIgnoreCase));

    public void MakeMountFail(string mountPoint, Exception exception) => mountFailures[mountPoint] = exception;

    /// <summary>The unmount call at <paramref name="mountPoint"/> only actually clears the fake's
    /// mount table on its <paramref name="callNumber"/>-th invocation (1-based). Use a large value
    /// to simulate "never confirms"; use 2 to simulate "the clean attempt does not confirm but the
    /// forced-escalation retry does".</summary>
    public void ConfirmUnmountAfterCall(string mountPoint, int callNumber) => confirmUnmountAfterCall[mountPoint] = callNumber;

    public void MakeListMountsThrowOnce(Exception exception) => listMountsThrowsOnce = exception;

    /// <summary>Every <see cref="UnmountAsync"/> call throws <paramref name="exception"/> (after
    /// being recorded) until <see cref="StopThrowingFromUnmount"/>. The mount table is NOT touched
    /// while throwing. bs-x57: pass a <see cref="TaskCanceledException"/> to model an rc/HTTP
    /// timeout, which is an OperationCanceledException that is not the supervisor's shutdown.</summary>
    public void MakeUnmountThrow(Exception exception) => unmountThrows = exception;

    public void StopThrowingFromUnmount() => unmountThrows = null;

    /// <summary>Every <see cref="ListMountsAsync"/> call throws until
    /// <see cref="StopThrowingFromListMounts"/> (the persistent counterpart of
    /// <see cref="MakeListMountsThrowOnce"/>).</summary>
    public void MakeListMountsThrow(Exception exception) => listMountsThrows = exception;

    public void StopThrowingFromListMounts() => listMountsThrows = null;

    /// <summary>Every <see cref="ListAsync"/> call (the deep probe's rc call) throws until
    /// <see cref="StopThrowingFromList"/>.</summary>
    public void MakeListThrow(Exception exception) => listThrows = exception;

    public void StopThrowingFromList() => listThrows = null;

    public int ListCallCount { get; private set; }

    /// <summary>The fs string of every <see cref="ListAsync"/> call, in order (bs-8cm).</summary>
    public List<string> ListFsArguments { get; } = [];

    /// <summary>The next <see cref="GetVersionAsync"/> call throws <paramref name="exception"/> --
    /// an <c>rclone rcd</c> that has not answered <c>core/version</c> yet (bs-brv/ADR-017's rcd-health
    /// gate on re-derivation after a resume or network change). One-shot, same shape as
    /// <see cref="MakeListMountsThrowOnce"/>: call again before a subsequent call if the test needs
    /// rcd to stay down across more than one gate check.</summary>
    public void MakeGetVersionThrowOnce(Exception exception) => getVersionThrowsOnce = exception;

    public int UnmountCallCountFor(string mountPoint) =>
        unmountCallCounts.TryGetValue(mountPoint, out var count) ? count : 0;

    public Task NoopAuthAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<RcloneVersionInfo> GetVersionAsync(CancellationToken cancellationToken)
    {
        GetVersionCallCount++;

        if (getVersionThrowsOnce is not null)
        {
            var exception = getVersionThrowsOnce;
            getVersionThrowsOnce = null;
            return Task.FromException<RcloneVersionInfo>(exception);
        }

        return Task.FromResult(new RcloneVersionInfo { Version = "v1.71.2" });
    }

    public Task CreateConfigAsync(
        string remoteName, string type, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    public Task<IReadOnlyDictionary<string, string>?> GetConfigAsync(string remoteName, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, string>?>(null);

    public Task<RcloneMountResult> MountAsync(RcloneMountRequest request, CancellationToken cancellationToken)
    {
        MountCalls.Add(request);

        if (mountFailures.Remove(request.MountPoint, out var exception))
        {
            return Task.FromException<RcloneMountResult>(exception);
        }

        mounts.RemoveAll(m => string.Equals(m.MountPoint, request.MountPoint, StringComparison.OrdinalIgnoreCase));
        mounts.Add(new RcloneMountInfo { Fs = request.Fs, MountPoint = request.MountPoint, MountedOn = DateTimeOffset.UnixEpoch });
        return Task.FromResult(new RcloneMountResult { MountPoint = request.MountPoint });
    }

    public Task UnmountAsync(string mountPoint, CancellationToken cancellationToken)
    {
        UnmountCalls.Add(mountPoint);

        var count = unmountCallCounts.TryGetValue(mountPoint, out var existing) ? existing + 1 : 1;
        unmountCallCounts[mountPoint] = count;

        if (unmountThrows is not null)
        {
            return Task.FromException(unmountThrows);
        }

        var confirmAt = confirmUnmountAfterCall.TryGetValue(mountPoint, out var n) ? n : 1;
        if (count >= confirmAt)
        {
            mounts.RemoveAll(m => string.Equals(m.MountPoint, mountPoint, StringComparison.OrdinalIgnoreCase));
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RcloneMountInfo>> ListMountsAsync(CancellationToken cancellationToken)
    {
        ListMountsCallCount++;

        if (listMountsThrows is not null)
        {
            return Task.FromException<IReadOnlyList<RcloneMountInfo>>(listMountsThrows);
        }

        if (listMountsThrowsOnce is not null)
        {
            var exception = listMountsThrowsOnce;
            listMountsThrowsOnce = null;
            return Task.FromException<IReadOnlyList<RcloneMountInfo>>(exception);
        }

        return Task.FromResult<IReadOnlyList<RcloneMountInfo>>(mounts.ToList());
    }

    // ------------------------------------------------------------------------------------------
    // VFS (bs-obf): by default one idle, healthy VFS per mounted fs, with constant counters.
    // ------------------------------------------------------------------------------------------

    private RcloneVfsStats vfsStats = IdleVfs.Stats();
    private IReadOnlyList<RcloneVfsQueueItem> vfsQueue = IdleVfs.EmptyQueue;
    private IReadOnlyList<string>? vfsNamesOverride;
    private Exception? vfsListThrows;
    private Exception? vfsStatsThrows;
    private Exception? vfsQueueThrows;

    public int VfsListCallCount { get; private set; }
    public int VfsStatsCallCount { get; private set; }
    public int VfsQueueCallCount { get; private set; }

    /// <summary>The fs argument of every <c>vfs/stats</c> call, in order.</summary>
    public List<string> VfsStatsFsArguments { get; } = [];

    /// <summary>The fs argument of every <c>vfs/queue</c> call, in order.</summary>
    public List<string> VfsQueueFsArguments { get; } = [];

    /// <summary>When true, every VFS call waits for its token to be cancelled and then throws
    /// <see cref="OperationCanceledException"/> -- an rcd that has stopped answering. Honours the
    /// token exactly as the real client does, so the supervisor's own timeout is what ends it.</summary>
    public bool HangVfsCalls { get; set; }

    /// <summary>What <c>vfs/stats</c> answers from now on, whatever the fs.</summary>
    public void SetVfsStats(RcloneVfsStats stats) => vfsStats = stats;

    public void SetVfsQueue(params RcloneVfsQueueItem[] queue) => vfsQueue = queue;

    /// <summary>What <c>vfs/list</c> answers from now on, instead of the fs of each mounted drive.</summary>
    public void SetVfsNames(params string[] names) => vfsNamesOverride = names;

    public void MakeVfsListThrow(Exception exception) => vfsListThrows = exception;

    public void MakeVfsStatsThrow(Exception exception) => vfsStatsThrows = exception;

    public void MakeVfsQueueThrow(Exception exception) => vfsQueueThrows = exception;

    public void StopThrowingFromVfs() => (vfsListThrows, vfsStatsThrows, vfsQueueThrows) = (null, null, null);

    public async Task<IReadOnlyList<string>> ListVfsAsync(CancellationToken cancellationToken)
    {
        VfsListCallCount++;
        await MaybeHangAsync(cancellationToken);
        return vfsListThrows is not null
            ? throw vfsListThrows
            : vfsNamesOverride ?? IdleVfs.NamesFor(mounts);
    }

    public async Task<RcloneVfsStats> GetVfsStatsAsync(string fs, CancellationToken cancellationToken)
    {
        VfsStatsCallCount++;
        VfsStatsFsArguments.Add(fs);
        await MaybeHangAsync(cancellationToken);
        return vfsStatsThrows is not null ? throw vfsStatsThrows : vfsStats;
    }

    public async Task<IReadOnlyList<RcloneVfsQueueItem>> GetVfsQueueAsync(string fs, CancellationToken cancellationToken)
    {
        VfsQueueCallCount++;
        VfsQueueFsArguments.Add(fs);
        await MaybeHangAsync(cancellationToken);
        return vfsQueueThrows is not null ? throw vfsQueueThrows : vfsQueue;
    }

    /// <summary>The fs string of every <c>vfs/refresh</c> (the mounted deep probe's call, bs-8cm).</summary>
    public List<string> VfsRefreshFsArguments { get; } = [];

    private Exception? vfsRefreshThrows;

    public void MakeVfsRefreshThrow(Exception exception) => vfsRefreshThrows = exception;

    public async Task RefreshVfsAsync(string fs, CancellationToken cancellationToken)
    {
        VfsRefreshFsArguments.Add(fs);
        await MaybeHangAsync(cancellationToken);
        if (vfsRefreshThrows is not null)
        {
            throw vfsRefreshThrows;
        }
    }

    private readonly object vfsCallGate = new();
    private int vfsCallTotal;
    private readonly List<(int Total, TaskCompletionSource Signal)> vfsCallWaiters = [];

    /// <summary>Every VFS call so far (list + stats + queue).</summary>
    public int VfsCallTotal
    {
        get
        {
            lock (vfsCallGate)
            {
                return vfsCallTotal;
            }
        }
    }

    /// <summary>How long <see cref="WaitForVfsCallAsync"/> waits before it fails. Generous: it only matters
    /// when the supervisor has regressed and the call never comes, so the run fails instead of hanging.</summary>
    private static readonly TimeSpan VfsCallWaitGuard = TimeSpan.FromSeconds(30);

    /// <summary>Completes once <paramref name="total"/> VFS calls have STARTED. Lets a test wait for
    /// a call that is about to hang without racing the supervisor's continuation. Fails with a
    /// <see cref="TimeoutException"/> after <see cref="VfsCallWaitGuard"/> rather than waiting forever.</summary>
    public Task WaitForVfsCallAsync(int total)
    {
        lock (vfsCallGate)
        {
            if (vfsCallTotal >= total)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            vfsCallWaiters.Add((total, signal));
            return signal.Task.WaitAsync(VfsCallWaitGuard);
        }
    }

    private void NoteVfsCall()
    {
        lock (vfsCallGate)
        {
            vfsCallTotal++;
            foreach (var waiter in vfsCallWaiters.Where(w => vfsCallTotal >= w.Total).ToList())
            {
                waiter.Signal.TrySetResult();
                vfsCallWaiters.Remove(waiter);
            }
        }
    }

    private async Task MaybeHangAsync(CancellationToken cancellationToken)
    {
        NoteVfsCall();
        if (HangVfsCalls)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    public Task<IReadOnlyList<RcloneListItem>> ListAsync(string fs, string remote, CancellationToken cancellationToken)
    {
        ListCallCount++;
        ListFsArguments.Add(fs);

        return listThrows is not null
            ? Task.FromException<IReadOnlyList<RcloneListItem>>(listThrows)
            : Task.FromResult<IReadOnlyList<RcloneListItem>>([]);
    }
}
