namespace Bosun.Tests.Probe.Fakes;

/// <summary>
/// A <see cref="TimeProvider"/> that passes everything to a <see cref="Configuration.Fakes.FakeTimeProvider"/> and also
/// remembers the callback of every timer created, so a test can run one AFTER the operation that armed it has finished
/// and disposed its timeout source -- what a real timer callback that was already in flight when the source was
/// disposed does (bs-qdry). The fake provider cannot show this: a disposed fake timer never fires.
/// </summary>
internal sealed class CallbackCapturingTimeProvider(Configuration.Fakes.FakeTimeProvider inner) : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<(TimerCallback Callback, object? State)> _callbacks = [];

    public Configuration.Fakes.FakeTimeProvider Inner => inner;

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        lock (_gate)
        {
            _callbacks.Add((callback, state));
        }

        return inner.CreateTimer(callback, state, dueTime, period);
    }

    /// <summary>Runs every captured timer callback whose state is a timeout source (or a weak reference to one,
    /// which is how the framework's own timer-backed source holds itself), the way a timer thread would. Returns how
    /// many it ran. Any exception a callback throws propagates: on a real timer thread it would be unhandled.</summary>
    public int InvokeTimeoutSourceCallbacks()
    {
        List<(TimerCallback Callback, object? State)> snapshot;
        lock (_gate)
        {
            snapshot = [.. _callbacks.Where(c => IsTimeoutSource(c.State))];
        }

        foreach (var (callback, state) in snapshot)
        {
            callback(state);
        }

        return snapshot.Count;
    }

    private static bool IsTimeoutSource(object? state) =>
        state is CancellationTokenSource
        || (state is not null
            && state.GetType() is { IsGenericType: true } type
            && type.GetGenericTypeDefinition() == typeof(WeakReference<>)
            && type.GetGenericArguments()[0] == typeof(CancellationTokenSource));
}
