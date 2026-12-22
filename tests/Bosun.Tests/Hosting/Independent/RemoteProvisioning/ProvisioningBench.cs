using System.Diagnostics;
using Bosun.Hosting;
using Bosun.Rclone;
using Bosun.Supervisor;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.Supervisor.Independent.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bosun.Tests.Hosting.Independent.RemoteProvisioning;

/// <summary>
/// The provisioning path alone: the real coordinator, ledger and remote provisioner over <see cref="RcdDouble"/>,
/// with the test in the place of rclone's status. The claim every test here checks, after every step, is the one
/// the supervisor relies on: <b>when the ledger says a remote holds a definition, it does.</b>
/// </summary>
internal sealed class ProvisioningBench : IDisposable
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    public ProvisioningBench(params Machine[] machines)
    {
        Machines = machines;
        Rcd = new RcdDouble(Clock, Gates);
        Store = new ReloadableConfigStoreDouble(Machine.Config(machines));
        Coordinator = new RemoteProvisioningCoordinator(
            Store,
            () => new RcloneRemoteProvisioner(Rcd, new KnownHosts(), NullLogger<RcloneRemoteProvisioner>.Instance),
            Ledger,
            () => Healthy,
            failures => Shown = failures,
            Clock,
            NullLogger.Instance);
        Store.ConfigChanged += (_, _) => Coordinator.Request(ProvisioningScope.Everything);
        Rcd.Start(null!);
    }

    public FakeTimeProvider Clock { get; } = new();

    public Gates Gates { get; } = new();

    public RcdDouble Rcd { get; }

    public RemoteLedger Ledger { get; } = new();

    public ReloadableConfigStoreDouble Store { get; }

    public RemoteProvisioningCoordinator Coordinator { get; }

    public bool Healthy { get; private set; } = true;

    public IReadOnlyDictionary<string, string> Shown { get; private set; } = new Dictionary<string, string>();

    public IReadOnlyList<Machine> Machines { get; private set; }

    public Machine Host(string key) => Machines.Single(m => m.Key == key);

    public bool IsConfirmed(string key) => Ledger.IsProvisioned(key, Host(key).At.ToDefinition());

    /// <summary>Startup: everything is asked for once and confirmed.</summary>
    public async Task<ProvisioningBench> ProvisionedAsync()
    {
        Coordinator.Request(ProvisioningScope.Everything);
        await UntilAsync(() => Machines.All(m => IsConfirmed(m.Key)), "every host is confirmed");
        await QuietAsync();
        return this;
    }

    public void Publish(params Machine[] machines)
    {
        Machines = machines;
        Rcd.Say($"config: {string.Join(", ", machines.Select(m => $"{m.Key} {RcdDouble.Show(m.At)}"))}");
        Store.Publish(Machine.Config(machines));
    }

    public void Move(string key, string site) => Publish([.. Machines.Select(m => m.Key == key ? m.MovedTo(site) : m)]);

    /// <summary>The process dies and rclone's status says so, as <c>StartupOrchestrator</c> passes it on.</summary>
    public void RcdDies()
    {
        Healthy = false;
        Rcd.Crash();
        Coordinator.Invalidate();
    }

    /// <summary>A new process is launched: every status that is not healthy, then healthy, then a request for everything.</summary>
    public void RcdComesBack()
    {
        Coordinator.Invalidate();
        Rcd.Start(null!);
        Healthy = true;
        Coordinator.Request(ProvisioningScope.Everything);
    }

    public async Task AdvanceAsync(TimeSpan total, TimeSpan? step = null)
    {
        // A call the test has just released lands now: its continuation runs on the thread pool, and on a busy machine
        // the clock could otherwise pass it and make the call land later than the test says (bs-ppn3).
        await QuietAsync();
        var by = step ?? TimeSpan.FromSeconds(1);
        for (var done = TimeSpan.Zero; done < total; done += by)
        {
            var due = Gates.Held.Where(g => g.CallerGaveUpAt is { } since && Clock.GetUtcNow() + by - since >= TimeSpan.FromSeconds(30)).ToList();
            foreach (var gate in due)
            {
                Rcd.Say($"release {gate.Point}: nearly 30 s since its caller gave up");
                gate.Release();
            }

            if (due.Count > 0)
            {
                // What was let go lands now, not in a race with the time that is about to pass.
                await QuietAsync();
            }

            Clock.Advance(by);
            await QuietAsync();
        }
    }

    /// <summary>Lets everything go that is held or armed, one at a time and in a fixed order, so that a seed is the
    /// same sequence every time.</summary>
    public async Task ReleaseAllAsync()
    {
        Gates.Disarm();
        while (Gates.Held is { Count: > 0 } held)
        {
            held[0].Release();
            await QuietAsync();
        }
    }

    public async Task HeldAsync(Gate gate) => await UntilAsync(() => gate.IsEntered, $"a call reaches {gate.Point}");

    public async Task UntilAsync(Func<bool> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            AssertTruthful();
            Assert.True(watch.Elapsed < Guard, Explain($"never happened: {what}"));
            await Task.Run(static () => { });
        }
    }

    public async Task QuietAsync()
    {
        var watch = Stopwatch.StartNew();
        var last = (-1, -1, false);
        for (var unchanged = 0; unchanged < 12;)
        {
            await Task.Run(static () => { });
            AssertTruthful();
            Assert.True(watch.Elapsed < Guard, Explain("the bench never became quiet"));
            var now = (Rcd.Total, Gates.Held.Count, Coordinator.WhenIdleAsync().IsCompleted);

            // A pass that is running while no call is held is at work in its own code, however long that takes.
            var working = Rcd.IsBusy || (now.Item2 == 0 && !now.Item3);
            unchanged = now == last && !working ? unchanged + 1 : 0;
            last = now;
        }
    }

    /// <summary>R1 and R3: the ledger never vouches for a remote that holds something else.</summary>
    public void AssertTruthful()
    {
        Assert.False(Rcd.Runaway, Explain($"more than {RcdDouble.CallLimit} calls: something repeats without a wait"));
        foreach (var machine in Machines.Where(m => Rcd.Alive && Ledger.IsProvisioned(m.Key, m.At.ToDefinition())))
        {
            // Read in this order: a remote that is being rewritten to the newest definition is unknown until
            // the call returns, so a confirmed one cannot be about to become right.
            var holds = Rcd.Remote(machine.Key);
            Assert.True(
                holds == machine.At || !Ledger.IsProvisioned(machine.Key, machine.At.ToDefinition()) || !Rcd.Alive,
                Explain($"the ledger says {machine.Key} is {RcdDouble.Show(machine.At)}, the remote says {(holds is null ? "nothing" : RcdDouble.Show(holds))}"));
        }
    }

    public string Explain(string problem) => string.Join(
        Environment.NewLine,
        [problem, "--- what happened ---", Rcd.Dump(), "--- held ---", .. Gates.Held.Select(g => g.Point), "--- shown ---", .. Shown.Select(s => $"{s.Key}: {s.Value}")]);

    public void Dispose()
    {
        Coordinator.Dispose();
        Rcd.End();
        Gates.ReleaseAll(forGood: true);
    }
}
