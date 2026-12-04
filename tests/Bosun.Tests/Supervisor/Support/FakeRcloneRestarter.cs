using Bosun.Rclone.Process;

namespace Bosun.Tests.Supervisor.Support;

/// <summary>
/// <see cref="IRcloneProcessRestarter"/> for supervisor tests (bs-7nc): counts the restarts the supervisor
/// asks for and never starts a process. <see cref="Gate"/> lets a test hold a restart open to prove the
/// supervisor does not wait for it; <see cref="Throws"/> makes it fail.
/// </summary>
internal sealed class FakeRcloneRestarter : IRcloneProcessRestarter
{
    private int calls;

    public int Calls => Volatile.Read(ref calls);

    private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the first restart has begun (the supervisor starts it on the thread pool).</summary>
    public Task Started => started.Task.WaitAsync(TimeSpan.FromSeconds(30)); // fails, not hangs, on a regression

    /// <summary>When set, the restart does not complete until this does.</summary>
    public TaskCompletionSource<bool>? Gate { get; set; }

    public Exception? Throws { get; set; }

    public async Task<bool> RestartAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref calls);
        started.TrySetResult();
        if (Throws is not null)
        {
            throw Throws;
        }

        return Gate is null || await Gate.Task.ConfigureAwait(false);
    }
}
