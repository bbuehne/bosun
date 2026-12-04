using Bosun.Probe;

namespace Bosun.Tests.Probe.Fakes;

/// <summary>
/// Fake <see cref="IMountProbeTransport"/> -- E4 must not block on E3's real rclone-backed
/// implementation, and the default test suite must not reach a real rclone rc anyway (CLAUDE.md
/// worktree safety). Same three behaviours as <see cref="FakeTcpProbeTransport"/>: succeed, throw,
/// or hang until cancelled. One behaviour serves both calls (<c>operations/list</c> before a mount,
/// <c>vfs/refresh</c> on a mounted host); <see cref="ListRequests"/> and <see cref="RefreshRequests"/>
/// say which one was made.
/// </summary>
internal sealed class FakeMountProbeTransport : IMountProbeTransport
{
    private Exception? _throws;
    private bool _hangs;

    /// <summary>Every <c>hostKey</c> passed to <see cref="ListMountFsAsync"/>, in call order.</summary>
    public List<string> ListRequests { get; } = [];

    /// <summary>Every <c>hostKey</c> passed to <see cref="RefreshMountedVfsAsync"/>, in call order.</summary>
    public List<string> RefreshRequests { get; } = [];

    public void SucceedsImmediately()
    {
        _throws = null;
        _hangs = false;
    }

    public void ThrowsImmediately(Exception exception)
    {
        _throws = exception;
        _hangs = false;
    }

    public void Hangs()
    {
        _throws = null;
        _hangs = true;
    }

    public Task ListMountFsAsync(string hostKey, CancellationToken cancellationToken)
    {
        ListRequests.Add(hostKey);
        return BehaveAsync(cancellationToken);
    }

    public Task RefreshMountedVfsAsync(string hostKey, CancellationToken cancellationToken)
    {
        RefreshRequests.Add(hostKey);
        return BehaveAsync(cancellationToken);
    }

    private async Task BehaveAsync(CancellationToken cancellationToken)
    {
        if (_throws is not null)
        {
            throw _throws;
        }

        if (_hangs)
        {
            var tcs = new TaskCompletionSource();
            await using var registration = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            await tcs.Task.ConfigureAwait(false);
        }
    }
}
