using Bosun.Configuration;
using Bosun.Terminal;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.Terminal.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bosun.Tests.Terminal;

/// <summary>
/// bs-dh6n: the fragment is written one config at a time and always ends as the newest, and a write that
/// failed is retried on the injected clock and stays visible until one succeeds. A scripted writer and a fake
/// clock; no file system, no real path.
/// </summary>
public sealed class FragmentRewriteSerializationTests
{
    private sealed class Store(BosunConfig initial) : IHostConfigStore
    {
        public BosunConfig Current { get; private set; } = initial;

        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged;
#pragma warning disable CS0067 // never raised
        public event EventHandler<ConfigReloadFailedEventArgs>? ConfigReloadFailed;
#pragma warning restore CS0067

        public void Raise(BosunConfig config)
        {
            Current = config;
            ConfigChanged?.Invoke(this, new ConfigChangedEventArgs(config));
        }
    }

    /// <summary>Records the host keys of each config it is given. A test holds the first write until it lets go.</summary>
    private sealed class ScriptedWriter : IFragmentWriter
    {
        private readonly object gate = new();
        private TaskCompletionSource? hold;
        private TaskCompletionSource? held;
        private TaskCompletionSource? entered;
        private Exception? failure;

        public List<string> Written { get; } = [];

        public int InFlight { get; private set; }

        public int MostInFlight { get; private set; }

        public void FailWith(Exception? exception) => failure = exception;

        public Task HoldNext()
        {
            hold = held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return entered.Task;
        }

        public void Release() => held!.TrySetResult();

        public async Task WriteAsync(BosunConfig config, CancellationToken cancellationToken = default)
        {
            TaskCompletionSource? mine;
            lock (gate)
            {
                InFlight++;
                MostInFlight = Math.Max(MostInFlight, InFlight);
                mine = hold;
                hold = null;
                entered?.TrySetResult();
            }

            try
            {
                if (mine is not null)
                {
                    await mine.Task.WaitAsync(cancellationToken);
                }

                if (failure is not null)
                {
                    throw failure;
                }

                lock (gate)
                {
                    Written.Add(string.Join(",", config.Hosts.Keys));
                }
            }
            finally
            {
                lock (gate)
                {
                    InFlight--;
                }
            }
        }
    }

    private static BosunConfig Config(params string[] keys) =>
        TerminalHostFixtures.Build([.. keys.Select(k => TerminalHostFixtures.Host(k))]);

    [Fact]
    public async Task Changes_that_arrive_while_a_write_is_running_are_written_after_it_one_at_a_time_ending_on_the_newest()
    {
        var store = new Store(Config("a"));
        var writer = new ScriptedWriter();
        using var coordinator = new FragmentRewriteCoordinator(writer, store, NullLogger<FragmentRewriteCoordinator>.Instance, new FakeTimeProvider());
        var began = writer.HoldNext();
        var initial = coordinator.WriteInitialAsync();
        await began;

        store.Raise(Config("b"));
        store.Raise(Config("c"));
        writer.Release();
        await initial;
        await coordinator.WaitForPendingWriteAsync();

        // The write that was running wrote the config it read; the next read the newest. The one in between
        // never needed to be written, and no two writes ever ran together.
        Assert.Equal("c", writer.Written[^1]);
        Assert.Equal(1, writer.MostInFlight);
        Assert.DoesNotContain("b", writer.Written);
    }

    [Fact]
    public async Task A_failed_write_is_retried_on_the_ladder_and_the_fault_is_raised_then_cleared()
    {
        var time = new FakeTimeProvider();
        var store = new Store(Config("a"));
        var writer = new ScriptedWriter();
        writer.FailWith(new IOException("disk full"));
        using var coordinator = new FragmentRewriteCoordinator(writer, store, NullLogger<FragmentRewriteCoordinator>.Instance, time);
        var faults = new List<string?>();
        coordinator.FaultChanged += faults.Add;

        var ex = await Assert.ThrowsAsync<IOException>(() => coordinator.WriteInitialAsync());
        Assert.Equal("disk full", ex.Message);
        Assert.Equal("disk full", coordinator.Fault);
        Assert.Equal(["disk full"], faults);

        // Still failing at the first rung (5 seconds): the fault is not re-announced.
        time.Advance(TimeSpan.FromSeconds(5));
        await coordinator.WaitForPendingWriteAsync();
        Assert.Equal("disk full", coordinator.Fault);
        Assert.Single(faults);

        // The cause goes away; the next rung (15 seconds) writes and clears it.
        writer.FailWith(null);
        time.Advance(TimeSpan.FromSeconds(14));
        await coordinator.WaitForPendingWriteAsync();
        Assert.Equal("disk full", coordinator.Fault);

        time.Advance(TimeSpan.FromSeconds(1));
        await coordinator.WaitForPendingWriteAsync();

        Assert.Null(coordinator.Fault);
        Assert.Equal(["disk full", null], faults);
        Assert.Equal("a", writer.Written[^1]);

        // Nothing left to retry.
        time.Advance(TimeSpan.FromHours(1));
        Assert.Single(writer.Written);
    }

    [Fact]
    public async Task A_retry_writes_the_config_of_the_moment_not_the_one_that_failed()
    {
        var time = new FakeTimeProvider();
        var store = new Store(Config("a"));
        var writer = new ScriptedWriter();
        writer.FailWith(new IOException("disk full"));
        using var coordinator = new FragmentRewriteCoordinator(writer, store, NullLogger<FragmentRewriteCoordinator>.Instance, time);
        await Assert.ThrowsAsync<IOException>(() => coordinator.WriteInitialAsync());

        writer.FailWith(null);
        store.Raise(Config("a", "b"));
        await coordinator.WaitForPendingWriteAsync();

        Assert.Equal("a,b", writer.Written[^1]);
        Assert.Null(coordinator.Fault);
    }

    [Fact]
    public async Task A_config_change_after_a_failure_tries_at_once_without_waiting_out_the_ladder()
    {
        var time = new FakeTimeProvider();
        var store = new Store(Config("a"));
        var writer = new ScriptedWriter();
        writer.FailWith(new IOException("disk full"));
        using var coordinator = new FragmentRewriteCoordinator(writer, store, NullLogger<FragmentRewriteCoordinator>.Instance, time);
        await Assert.ThrowsAsync<IOException>(() => coordinator.WriteInitialAsync());

        writer.FailWith(null);
        store.Raise(Config("b"));
        await coordinator.WaitForPendingWriteAsync();

        Assert.Equal("b", writer.Written[^1]);
        Assert.Null(coordinator.Fault);
    }

    [Fact]
    public async Task Disposed_it_writes_nothing_more_and_the_retry_timer_is_gone()
    {
        var time = new FakeTimeProvider();
        var store = new Store(Config("a"));
        var writer = new ScriptedWriter();
        writer.FailWith(new IOException("disk full"));
        var coordinator = new FragmentRewriteCoordinator(writer, store, NullLogger<FragmentRewriteCoordinator>.Instance, time);
        await Assert.ThrowsAsync<IOException>(() => coordinator.WriteInitialAsync());

        coordinator.Dispose();
        writer.FailWith(null);
        time.Advance(TimeSpan.FromHours(1));

        Assert.Empty(writer.Written);
    }

    [Fact]
    public async Task A_fault_handler_that_throws_does_not_stop_later_writes()
    {
        var time = new FakeTimeProvider();
        var store = new Store(Config("a"));
        var writer = new ScriptedWriter();
        writer.FailWith(new IOException("disk full"));
        using var coordinator = new FragmentRewriteCoordinator(writer, store, NullLogger<FragmentRewriteCoordinator>.Instance, time);
        coordinator.FaultChanged += _ => throw new InvalidOperationException("a subscriber threw");

        // The fault is raised while a newer config is already waiting: the loop must neither die nor stay
        // marked as running.
        var began = writer.HoldNext();
        var initial = coordinator.WriteInitialAsync();
        await began;
        store.Raise(Config("b"));
        writer.Release();
        await Assert.ThrowsAsync<IOException>(() => initial);
        await coordinator.WaitForPendingWriteAsync();

        writer.FailWith(null);
        store.Raise(Config("c"));
        await coordinator.WaitForPendingWriteAsync();

        Assert.Equal("c", writer.Written[^1]);
        Assert.Null(coordinator.Fault);
    }
}
