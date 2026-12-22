using System.Diagnostics;
using Bosun.Configuration;
using Bosun.Terminal;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.Supervisor.Independent.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using static Bosun.Tests.Hosting.Independent.RemoteProvisioning.Machine;

namespace Bosun.Tests.Hosting.Independent.RemoteProvisioning;

/// <summary>
/// bs-dh6n, R4 and R7 for the Windows Terminal fragment: the file ends as the newest config, one write at a time,
/// and a write that fails is retried, reported and cleared whatever its handlers do. In memory only.
/// </summary>
[Collection(RemoteProvisioningCollection.Name)]
public sealed class FragmentLoopSpecTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    /// <summary>A store whose <see cref="Current"/> a test can hook, for what happens as the loop reads it.</summary>
    private sealed class HookedStore(BosunConfig config) : IHostConfigStore
    {
        private volatile BosunConfig current = config;

        public Action? OnRead { get; set; }

        public BosunConfig Current
        {
            get
            {
                OnRead?.Invoke();
                return current;
            }
        }

        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged;

        public event EventHandler<ConfigReloadFailedEventArgs>? ConfigReloadFailed
        {
            add { }
            remove { }
        }

        public void Publish(BosunConfig next)
        {
            current = next;
            ConfigChanged?.Invoke(this, new ConfigChangedEventArgs(next));
        }
    }

    private static BosunConfig Config(string site) => Machine.Config(Persistent("nas", "P:", site));

    private static FragmentRewriteCoordinator Coordinator(IFragmentWriter writer, IHostConfigStore store, FakeTimeProvider clock) =>
        new(writer, store, NullLogger<FragmentRewriteCoordinator>.Instance, clock);

    [Fact]
    public async Task Changes_during_a_slow_write_end_on_the_newest_and_never_overlap()
    {
        var store = new ReloadableConfigStoreDouble(Config("a"));
        var writer = new FragmentDouble();
        using var coordinator = Coordinator(writer, store, new FakeTimeProvider());
        writer.HoldNext();
        store.Publish(Config("b"));
        for (var i = 0; i < 20; i++)
        {
            store.Publish(Config($"b{i}"));
        }

        writer.Release();
        await coordinator.WaitForPendingWriteAsync().WaitAsync(Guard);

        Assert.Same(store.Current, writer.OnDisk);
        Assert.Equal(1, writer.MostAtOnce);
        Assert.Equal(2, writer.Started);
    }

    [Fact]
    public async Task Handlers_that_throw_on_the_fault_and_on_its_end_stop_neither_the_retries_nor_later_writes()
    {
        var clock = new FakeTimeProvider();
        var store = new ReloadableConfigStoreDouble(Config("a"));
        var writer = new FragmentDouble();
        using var coordinator = Coordinator(writer, store, clock);
        List<string?> said = [];
        coordinator.FaultChanged += fault =>
        {
            said.Add(fault);
            throw new InvalidOperationException("a handler threw");
        };

        writer.Fail("access denied");
        store.Publish(Config("b"));
        await coordinator.WaitForPendingWriteAsync().WaitAsync(Guard);
        Assert.Equal("access denied", coordinator.Fault);
        foreach (var rung in new[] { 5, 15, 30, 60, 300, 300 })
        {
            var writes = writer.Started;
            clock.Advance(TimeSpan.FromSeconds(rung - 1));
            Assert.Equal(writes, writer.Started);
            clock.Advance(TimeSpan.FromSeconds(1));
            await coordinator.WaitForPendingWriteAsync().WaitAsync(Guard);
            Assert.Equal(writes + 1, writer.Started);
        }

        writer.Mend();
        clock.Advance(TimeSpan.FromSeconds(300));
        await coordinator.WaitForPendingWriteAsync().WaitAsync(Guard);
        Assert.Null(coordinator.Fault);
        Assert.Same(store.Current, writer.OnDisk);
        Assert.Equal(["access denied", null], said);

        store.Publish(Config("c"));
        await coordinator.WaitForPendingWriteAsync().WaitAsync(Guard);
        Assert.Same(store.Current, writer.OnDisk);
        var done = writer.Started;
        clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(done, writer.Started);
    }

    [Fact]
    public async Task A_change_that_arrives_as_the_loop_breaks_is_still_written()
    {
        // The branch in RunAsync's finally that starts the next loop when a request is waiting. The loop is broken
        // where it has no catch of its own, reading the store, with a change arriving at that very moment.
        var store = new HookedStore(Config("a"));
        var writer = new FragmentDouble();
        using var coordinator = Coordinator(writer, store, new FakeTimeProvider());
        var newest = Config("c");
        var reads = 0;
        store.OnRead = () =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                store.Publish(newest);
                throw new IOException("the store could not be read");
            }
        };

        store.Publish(Config("b"));
        await coordinator.WaitForPendingWriteAsync().WaitAsync(Guard);

        Assert.Same(newest, writer.OnDisk);
        Assert.Equal(1, writer.MostAtOnce);

        // And it is a loop like any other afterwards.
        store.Publish(Config("d"));
        await coordinator.WaitForPendingWriteAsync().WaitAsync(Guard);
        Assert.Same(store.Current, writer.OnDisk);
    }

    [Fact]
    public async Task A_change_that_arrives_as_the_loop_goes_idle_never_starts_a_second_loop_beside_it()
    {
        // "One write at a time." The loop marks itself finished and lets go of its lock, and then marks itself
        // finished again: a change in between has started the next loop by then. Two threads, so the moment is hit
        // by trying; a miss proves nothing and a hit is always a real overlap.
        var writer = new BusyWriter();
        var store = new HookedStore(Config("a"));
        using var coordinator = Coordinator(writer, store, new FakeTimeProvider());
        BosunConfig[] configs = [Config("b"), Config("c"), Config("d")];
        var watch = Stopwatch.StartNew();
        await Task.Run(() =>
        {
            for (var i = 0; i < 20_000 && writer.MostAtOnce < 2 && watch.Elapsed < TimeSpan.FromSeconds(10); i++)
            {
                store.Publish(configs[i % 3]);
                var idle = coordinator.WaitForPendingWriteAsync();
                while (!idle.IsCompleted)
                {
                    Thread.SpinWait(1);
                }

                store.Publish(configs[(i + 1) % 3]);
                Thread.SpinWait(200);
                store.Publish(configs[(i + 2) % 3]);
            }
        });
        await coordinator.WaitForPendingWriteAsync().WaitAsync(Guard);

        Assert.True(writer.MostAtOnce == 1, $"{writer.MostAtOnce} writes at once, after {writer.Writes} writes");
    }

    /// <summary>A write that takes a little time on another thread, and counts the writes open at once.</summary>
    private sealed class BusyWriter : IFragmentWriter
    {
        private int running;
        private int most;
        private int writes;

        public int MostAtOnce => Volatile.Read(ref most);

        public int Writes => Volatile.Read(ref writes);

        public async Task WriteAsync(BosunConfig config, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref writes);
            var now = Interlocked.Increment(ref running);
            if (now > Volatile.Read(ref most))
            {
                Volatile.Write(ref most, now);
            }

            await Task.Yield();
            Thread.SpinWait(2_000);
            Interlocked.Decrement(ref running);
        }
    }

    // ---- in the running application -------------------------------------------------------

    [Fact]
    public async Task A_fragment_that_cannot_be_written_at_startup_is_shown_retried_and_cleared_and_nothing_else_waits()
    {
        await using var world = new RemoteWorld(Persistent("nas", "P:"));
        world.Fragment.Fail("access denied");
        await world.StartedAsync();
        Assert.False(world.Orchestrator.Current.TerminalFragmentWritten);
        Assert.Contains("access denied", world.Orchestrator.Current.TerminalFragmentFaultMessage, StringComparison.Ordinal);
        Assert.True(world.IsMountedRight("nas"), world.Explain("mounting waited for the fragment"));

        world.Fragment.Mend();
        await world.AdvanceAsync(TimeSpan.FromSeconds(6));
        world.AssertEverythingIsTheNewest();

        world.Fragment.Fail("access denied again");
        world.Edit("nas", m => m.MovedTo("b"));
        await world.QuietAsync();
        Assert.Contains("again", world.Orchestrator.Current.TerminalFragmentFaultMessage, StringComparison.Ordinal);
        await world.AdvanceAsync(TimeSpan.FromHours(1), TimeSpan.FromSeconds(5));
        Assert.InRange(world.Fragment.Started, 5, 25);

        world.Fragment.Mend();
        await world.AdvanceAsync(TimeSpan.FromMinutes(6), TimeSpan.FromSeconds(5));
        world.AssertEverythingIsTheNewest();
    }
}
