using System.Runtime.ExceptionServices;
using Bosun.Configuration;
using Bosun.Probe;
using Microsoft.Extensions.Logging;

namespace Bosun.Terminal;

/// <summary>
/// Keeps the Windows Terminal fragment in sync with the live config: an explicit initial write,
/// then a rewrite on every subsequent <see cref="IHostConfigStore.ConfigChanged"/> (bs-k41's
/// "rewrite on config change" requirement).
/// </summary>
/// <remarks>
/// <b>Registered in <c>BosunHostFactory</c> as a resolvable singleton, but deliberately NOT an
/// <see cref="Microsoft.Extensions.Hosting.IHostedService"/> and NOT constructor-injected anywhere
/// (bs-3lt).</b> <c>StartupOrchestrator</c>'s own class remarks (ADR-012) are explicit that
/// <c>IHostConfigStore</c> must be resolved from <see cref="IServiceProvider"/> by exactly one
/// place, wrapped in a try/catch, because its registered factory does real synchronous file I/O and
/// throws on an invalid or unreadable first load -- and that an
/// <see cref="Microsoft.Extensions.Hosting.IHostedService"/> whose constructor (via DI activation,
/// which happens before <c>StartAsync</c> even runs and is NOT wrapped by the generic host)
/// resolves it independently would race that guarantee. <c>StartupOrchestrator</c> is therefore the
/// one and only place that ever calls <c>GetRequiredService&lt;FragmentRewriteCoordinator&gt;()</c>
/// -- immediately after confirming config loaded successfully, before WinFsp detection or rclone
/// (ADR-012's degradation model: Terminal profiles are the half of Bosun that works when mounting
/// cannot). This class is fully built and tested in isolation from that wiring (a caller supplies an
/// already-resolved <see cref="IHostConfigStore"/> and <see cref="IFragmentWriter"/> directly), which
/// is what made it a one-line-per-call-site, low-risk wire-up once the ordering decision landed.
/// <para>
/// <b>One write at a time, always of the newest config (bs-dh6n).</b> Each write used to be its own
/// unserialised task given the config of the event that started it, so an older change could finish last and
/// leave the Terminal profiles of a config that is no longer the config. Now every trigger (the initial write
/// and each change) asks one loop to write, and the loop reads <see cref="IHostConfigStore.Current"/> when it
/// begins each write and writes again if another request arrived meanwhile, so the file ends as the newest
/// config whatever order the events ran in. The loop runs on the thread that asked until the writer first
/// waits; it never blocks the raising thread beyond that.
/// </para>
/// <para>
/// <b>A failed write is not forgotten.</b> It is retried on the injected clock, paced by
/// <c>global.backoff_seconds</c>, until one succeeds, and <see cref="Fault"/> (and <see cref="FaultChanged"/>)
/// say so meanwhile; a later success clears it. The previous fragment is untouched by a failed write
/// (<see cref="FragmentWriter"/> writes atomically), so a failure leaves profiles stale, not corrupt.
/// </para>
/// </remarks>
public sealed class FragmentRewriteCoordinator : IDisposable
{
    private readonly IFragmentWriter _writer;
    private readonly IHostConfigStore _store;
    private readonly ILogger<FragmentRewriteCoordinator> _logger;
    private readonly TimeProvider _time;

    private readonly object _sync = new();
    private readonly CancellationTokenSource _stopped = new();
    private bool _disposed;
    private bool _running;
    private bool _dirty;
    private ITimer? _retryTimer;
    private BackoffState _backoff = BackoffState.Initial;
    private Exception? _fault;
    private Exception? _lastAttemptFault;
    private TaskCompletionSource _idle = Completed();

    /// <summary>Completes when the loop next goes idle: every write requested so far has been attempted.
    /// Test-only seam (<see cref="WaitForPendingWriteAsync"/>) and the wait of <see cref="WriteInitialAsync"/>.</summary>
    private Task _pendingWrite = Task.CompletedTask;

    public FragmentRewriteCoordinator(
        IFragmentWriter writer, IHostConfigStore store, ILogger<FragmentRewriteCoordinator> logger, TimeProvider? time = null)
    {
        _writer = writer;
        _store = store;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _store.ConfigChanged += OnConfigChanged;
    }

    /// <summary>Why the fragment on disk is not the newest config's, or null when it is (or nothing has been
    /// written yet). Set by a failed write, cleared by the next successful one.</summary>
    public string? Fault
    {
        get
        {
            lock (_sync)
            {
                return _fault?.Message;
            }
        }
    }

    /// <summary>Raised, outside the coordinator's lock, when <see cref="Fault"/> changes: with the reason
    /// when a write failed, with null when one succeeded after a failure.</summary>
    public event Action<string?>? FaultChanged;

    /// <summary>
    /// Writes the fragment for whatever config the store is currently serving, and completes when that
    /// write (and any other that was already requested) has been attempted. Throws what the writer threw
    /// if the last attempt failed; the failure is also retried on a timer, whether or not the caller
    /// handles it. Callers invoke this once, explicitly, to seed the fragment at startup -- construction
    /// itself never does I/O (matches the "constructing a service does nothing" convention
    /// <c>BosunHostFactory</c> relies on for worktree safety).
    /// </summary>
    /// <remarks>
    /// The caller awaits this BECAUSE it wants to know the outcome (bs-3lt: <c>StartupOrchestrator</c>
    /// records a failure here into <c>StartupReadiness</c> with a causal reason), so unlike the
    /// <see cref="IHostConfigStore.ConfigChanged"/> handler it does not swallow the failure.
    /// </remarks>
    public async Task WriteInitialAsync(CancellationToken cancellationToken = default)
    {
        var done = RequestWrite();
        await done.WaitAsync(cancellationToken).ConfigureAwait(false);

        Exception? failure;
        lock (_sync)
        {
            failure = _lastAttemptFault;
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private void OnConfigChanged(object? sender, ConfigChangedEventArgs e) => _pendingWrite = RequestWrite();

    /// <summary>Awaits whatever rewrite is currently in flight (or the last one, if none is).
    /// Test-only seam -- production code never needs to wait for this, since a failed rewrite
    /// already can't take anything else down (see <see cref="RunAsync"/>).</summary>
    internal Task WaitForPendingWriteAsync() => _pendingWrite;

    private Task RequestWrite(bool resetLadder = true)
    {
        Task waiting;
        bool start;
        lock (_sync)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            _dirty = true;

            // A config change is a reason to try now, from the start of the ladder. The retry timer's own
            // request keeps the ladder where it is: only a write that fails again advances it.
            if (resetLadder)
            {
                _backoff = BackoffState.Initial;
            }

            DisposeRetryTimer();

            start = !_running;
            if (start)
            {
                _running = true;
                _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            waiting = _idle.Task;
        }

        if (start)
        {
            _ = RunAsync();
        }

        return waiting;
    }

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                lock (_sync)
                {
                    if (_disposed || !_dirty)
                    {
                        break;
                    }

                    _dirty = false;
                }

                // Read when the write begins, not when the event fired: the newest config wins.
                var config = _store.Current;
                Exception? failure = null;
                try
                {
                    await _writer.WriteAsync(config, _stopped.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stopped.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // A failed rewrite must never take anything else down with it -- the previous fragment
                    // (if any) is untouched (FragmentWriter writes atomically), so the worst outcome here is
                    // a stale fragment, not a corrupt one.
                    _logger.LogError(
                        ex, "Failed to write the Windows Terminal fragment; the profiles may be stale until a retry succeeds");
                    failure = ex;
                }

                OnAttempted(failure);
            }
        }
        catch (Exception ex)
        {
            // The writer is caught above, so this is what is left (a subscriber of Attempted, for one): logged,
            // and the finally below still ends the loop properly.
            _logger.LogError(ex, "The Windows Terminal fragment write loop failed");
        }
        finally
        {
            // The only place a loop ends, and it is one step under one lock: the loop is marked as no longer
            // running only if no request arrived since it last looked. A request that did (or one that arrived
            // after something threw) finds the loop still marked as running and so starts none of its own; this
            // runs the next, so two loops can never be running at once, and nobody waits on a loop that is gone.
            bool again;
            lock (_sync)
            {
                again = _dirty && !_disposed;
                if (!again)
                {
                    _running = false;
                    _idle.TrySetResult();
                }
            }

            if (again)
            {
                _ = RunAsync();
            }
        }
    }

    private void OnAttempted(Exception? failure)
    {
        var raise = false;
        string? message = null;
        lock (_sync)
        {
            _lastAttemptFault = failure;
            if (failure is null)
            {
                raise = _fault is not null;
                _fault = null;
                _backoff = BackoffState.Initial;
            }
            else
            {
                raise = _fault is null || _fault.Message != failure.Message;
                _fault = failure;
                message = failure.Message;
                if (!_dirty && !_disposed)
                {
                    // Nothing newer is waiting: try this config again later.
                    _backoff = _backoff.RecordFailure();
                    var delay = TimeSpan.FromSeconds(Math.Max(_backoff.NextDelaySeconds(_store.Current.Global.BackoffSeconds), 1));
                    DisposeRetryTimer();
                    _retryTimer = _time.CreateTimer(OnRetryTimer, null, delay, Timeout.InfiniteTimeSpan);
                }
            }
        }

        if (raise)
        {
            try
            {
                FaultChanged?.Invoke(message);
            }
            catch (Exception ex)
            {
                // A subscriber's fault is not the writer's: the loop goes on, and so does every later write.
                _logger.LogError(ex, "A handler of the Windows Terminal fragment fault threw");
            }
        }
    }

    private void OnRetryTimer(object? state) => _pendingWrite = RequestWrite(resetLadder: false);

    private void DisposeRetryTimer()
    {
        _retryTimer?.Dispose();
        _retryTimer = null;
    }

    private static TaskCompletionSource Completed()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.TrySetResult();
        return tcs;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _dirty = false;
            DisposeRetryTimer();
        }

        _store.ConfigChanged -= OnConfigChanged;
        try
        {
            _stopped.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
