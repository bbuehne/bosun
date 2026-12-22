using Bosun.Configuration;
using Bosun.Rclone.Process;
using Bosun.Supervisor;
using Bosun.Tests.Hosting.Independent.StartupWindow;
using Bosun.Tests.Supervisor.Fakes;
using Bosun.Tests.Supervisor.Independent.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using FakeTimeProvider = Bosun.Tests.Configuration.Fakes.FakeTimeProvider;

namespace Bosun.Tests.Supervisor.Independent.RetryAndReconcile;

/// <summary>
/// Independent test-author harness for bs-j2tc, bs-v3ka, bs-nhvs and bs-745r: a real
/// <see cref="MountSupervisor"/> on its own running loop, over the rclone and probe doubles of the startup
/// window. Written from CLAUDE.md section 2, docs/ARCHITECTURE.md section 4 and ADR-012 (amendment 3),
/// ADR-015, ADR-017, ADR-022 and ADR-023.
/// </summary>
/// <remarks>
/// <para>No sleeps and no wall clock. <see cref="Guard"/> only turns a hang into a failure. Nothing is
/// spawned and no drive exists.</para>
/// <para>The supervisor either has nothing left to do (after <see cref="QuiesceAsync"/>) or is held inside one
/// call (a <see cref="Hold"/>). Events are raised only then, so what the tape shows has one order.</para>
/// </remarks>
internal sealed class SupervisorWorld : IAsyncDisposable
{
    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private readonly CancellationTokenSource shutdown = new();
    private readonly Task loop;
    private readonly List<IReadOnlyList<(WorldMount Mount, bool Stuck)>> upAtSuspend = [];
    private readonly List<(int Index, IReadOnlyList<HostSpec> Hosts)> raised;
    private readonly List<(int Index, int Edit)> applied = [];
    private bool startQueued;

    /// <param name="hosts">The configuration.</param>
    /// <param name="survivors">Mounts the first rcd already holds when the supervisor asks.</param>
    public SupervisorWorld(HostSpec[] hosts, params HostSpec[] survivors)
    {
        Hosts = hosts;
        raised = [(-1, hosts)];
        Rclone = new WorldRclone(Tape, Checkpoints);
        Probe = new WorldProbe(Tape, Checkpoints, Rclone);
        foreach (var survivor in survivors)
        {
            Rclone.SurviveFromAnEarlierRun(survivor);
        }

        Rclone.Start(new RcloneProcessStartInfo { ExecutablePath = "never-run", Arguments = [] });
        ConfigStore = new ReloadableConfigStoreDouble(HostSpec.Parse(hosts));
        Provision(hosts);
        Supervisor = new MountSupervisor(
            ConfigStore, Rclone, Probe, new FakeDriveTypeReader(), Time, NullLogger<MountSupervisor>.Instance);
        loop = Supervisor.RunAsync(shutdown.Token);
    }

    public Tape Tape { get; } = new();

    public Checkpoints Checkpoints { get; } = new();

    public WorldRclone Rclone { get; }

    public WorldProbe Probe { get; }

    public FakeTimeProvider Time { get; } = new();

    public ReloadableConfigStoreDouble ConfigStore { get; }

    public MountSupervisor Supervisor { get; }

    public IReadOnlyList<HostSpec> Hosts { get; private set; }

    public bool Asleep { get; private set; }

    // ------------------------------------------------------------------------------------------
    // Events. Each returns the command's own task; it is not awaited here, a hold may be ahead of it.
    // ------------------------------------------------------------------------------------------

    /// <summary>Queues the start, and returns once it and everything it leads to is done.</summary>
    public async Task StartedAsync()
    {
        await Start().WaitAsync(Guard);
        await QuiesceAsync();
    }

    public Task Start()
    {
        startQueued = true;
        return Supervisor.StartAsync();
    }

    /// <summary>Occupies the supervisor until the returned source is completed, so that what is queued behind
    /// it meets it in the queue.</summary>
    public TaskCompletionSource Block()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Supervisor.Enqueue(_ => release.Task);
        return release;
    }

    public Task Suspend(CancellationToken callersToken = default)
    {
        Asleep = true;

        // A suspend that runs before the start has nobody to unmount for: what is up then is the start's to deal
        // with, or the resume's, and the tests that raise one say which.
        // A drive whose unmount rcd is working on has had its unmount.
        var up = Rclone.RecordSuspend();
        upAtSuspend.Add(startQueued ? [.. up.Select(m => (m, Rclone.IsStuck(m.Drive)))] : []);
        var suspend = Supervisor.SuspendAsync(callersToken);
        Tape.Record(Happened.SuspendSeen);
        return suspend;
    }

    public Task Resume()
    {
        Asleep = false;
        Tape.Record(Happened.Resume);
        return Supervisor.ResumeAsync();
    }

    public Task Edit(params HostSpec[] hosts)
    {
        Hosts = hosts;
        Provision(hosts);
        var edit = raised.Count;
        raised.Add((Tape.Record(Happened.ConfigPublished), hosts));
        var config = HostSpec.Parse(hosts);
        ConfigStore.Publish(config);
        var task = Supervisor.ConfigChangedAsync(config);

        // Runs right behind the edit: from here on the supervisor knows no older definition.
        Supervisor.Enqueue(_ =>
        {
            lock (applied)
            {
                applied.Add((Tape.Count, edit));
            }

            return Task.CompletedTask;
        });
        return task;
    }

    /// <summary>One host's entry changed, added or (null) removed; the others stay.</summary>
    public Task Edit(string key, Func<HostSpec?, HostSpec?> change)
    {
        var changed = change(Hosts.SingleOrDefault(h => h.Key == key));
        return Edit([.. Hosts.Where(h => h.Key != key), .. changed is null ? Array.Empty<HostSpec>() : [changed]]);
    }

    public async Task ReachAsync(Hold hold)
    {
        try
        {
            await hold.Entered.WaitAsync(Guard);
        }
        catch (TimeoutException ex)
        {
            throw new InvalidOperationException(Explain($"{hold.Point} was never reached"), ex);
        }
    }

    /// <summary>Everything raised so far, and everything it led to, is done. Never call it while a hold that
    /// nothing will end is in the way.</summary>
    public async Task QuiesceAsync()
    {
        var unchanged = 0;
        var last = (-1, -1);
        while (unchanged < 3)
        {
            var marker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Supervisor.Enqueue(_ =>
            {
                marker.TrySetResult();
                return Task.CompletedTask;
            });
            try
            {
                await marker.Task.WaitAsync(Guard);
            }
            catch (TimeoutException ex)
            {
                throw new InvalidOperationException(
                    Explain($"the supervisor is stuck; held at [{string.Join("; ", Checkpoints.Holding())}], loop: {loop.Status}"), ex);
            }

            var now = (Tape.Count, Supervisor.GetTransitionHistory().FirstOrDefault()?.GetHashCode() ?? 0);
            unchanged = now == last ? unchanged + 1 : 0;
            last = now;
        }
    }

    public async Task QuiesceAsync(Task command)
    {
        await QuiesceAsync();
        await command.WaitAsync(Guard);
    }

    /// <summary>Lets the time pass in steps of five seconds, the shortest interval the supervisor uses.</summary>
    public async Task PassAsync(TimeSpan time)
    {
        for (var left = time; left > TimeSpan.Zero; left -= TimeSpan.FromSeconds(5))
        {
            Time.Advance(left < TimeSpan.FromSeconds(5) ? left : TimeSpan.FromSeconds(5));
            await QuiesceAsync();
        }
    }

    // ------------------------------------------------------------------------------------------
    // Looking at it
    // ------------------------------------------------------------------------------------------

    public HostMountSnapshot? Find(string key) => Supervisor.GetSnapshot().SingleOrDefault(s => s.HostKey == key);

    public MountState State(string key) => Find(key)?.State ?? throw new InvalidOperationException(Explain($"{key} is not supervised"));

    /// <summary>What each letter shows, as <c>P: nas</c>.</summary>
    public string Up => string.Join(", ", Rclone.Mounts.Select(m => $"{m.Drive} {m.Host}"));

    public int Sent(Happened what, string? key = null, int since = 0) => Tape.Of(what, key).Count(e => e.Index >= since);

    public IReadOnlyList<DrainCause?> DrainCauses(string key) =>
        [.. Supervisor.GetTransitionHistory().Reverse().Where(t => t.HostKey == key && t.To == MountState.Draining).Select(t => t.DrainCause)];

    /// <summary>
    /// What no order of events may break. Call it when the supervisor is quiet.
    /// <list type="number">
    /// <item>I1: <c>Mounting</c> is entered only from <c>Ready</c>; every mount/mount follows a passed shallow and
    /// then a passed deep probe, both sent after the host's previous mount and after the last wake.</item>
    /// <item>I8: no mount/mount between a suspend and the resume after it; a drive that was up when a suspend
    /// arrived is unmounted before anything else is started for its host; and once the suspend is handled no
    /// drive is up, unless rcd itself will not let go of it.</item>
    /// <item>No mount/mount at a letter that still holds a mount.</item>
    /// <item>No probe and no mount for a host that no config the supervisor may know of enables, and no mount at
    /// a letter none of them gives it.</item>
    /// </list>
    /// </summary>
    public void AssertRules()
    {
        Assert.True(Rclone.Violations.Count == 0, Explain(string.Join("; ", Rclone.Violations)));
        foreach (var entry in Supervisor.GetTransitionHistory())
        {
            Assert.True(
                entry.To != MountState.Mounting || entry.From == MountState.Ready,
                Explain($"{entry.HostKey} entered Mounting from {entry.From} (I1)"));
        }

        var entries = Tape.Entries;
        var asleep = false;
        var toldOfIt = false;
        var lastWake = -1;
        var suspends = 0;
        foreach (var entry in entries)
        {
            switch (entry.What)
            {
                case Happened.Suspend:
                    asleep = true;
                    toldOfIt = false;
                    foreach (var (mount, stuck) in upAtSuspend[suspends++])
                    {
                        AssertUnmountedNext(entries, entry.Index, mount, stuck);
                    }

                    break;
                case Happened.SuspendSeen:
                    toldOfIt = true;
                    break;
                case Happened.Resume:
                    lastWake = asleep ? entry.Index : lastWake;
                    asleep = false;
                    break;
                case Happened.MountSent:
                    Assert.False(asleep && toldOfIt, Explain($"mount/mount while suspended (I8): {entry}"));
                    if (asleep && entry.Ok)
                    {
                        // Sent before the suspend reached the supervisor: allowed, but the drive may not outlive it.
                        AssertUnmountedNext(entries, entry.Index, new WorldMount(entry.Host!, entry.Drive!, "", ""), Rclone.IsStuck(entry.Drive!));
                    }

                    AssertFreshlyProbed(entries, entry, lastWake);
                    AssertWanted(entry, entry.Index);
                    break;
                case Happened.ShallowProbe or Happened.DeepProbe or Happened.MountedProbe:
                    AssertWanted(entry, entry.StartedAt);
                    break;
            }
        }

        if (Asleep)
        {
            Assert.True(Rclone.Mounts.All(m => Rclone.IsStuck(m.Drive)), Explain("a drive is up while suspended (I8)"));
            Assert.True(
                Supervisor.GetSnapshot().All(s => s.State is not (MountState.Mounted or MountState.Mounting)),
                Explain("a host is mounted while suspended (I8)"));
        }
    }

    /// <summary>The supervised hosts are the configured ones, each at rest where its tier says, and every letter
    /// shows the files of the host that has it now.</summary>
    /// <param name="parked">Persistent hosts the user unmounted.</param>
    /// <param name="undecided">Persistent hosts of which the test does not claim whether they are parked.</param>
    public void AssertAtRest(IReadOnlySet<string>? parked = null, IReadOnlySet<string>? undecided = null)
    {
        AssertRules();
        var up = Rclone.Mounts.ToDictionary(m => m.Host, StringComparer.Ordinal);
        var snapshots = Supervisor.GetSnapshot().ToDictionary(s => s.HostKey, StringComparer.Ordinal);
        AssertSame("supervised hosts", Hosts.Select(h => h.Key), snapshots.Keys);
        AssertSame("hosts with a drive that none should have", [], up.Keys.Except(Hosts.Select(h => h.Key)));
        foreach (var host in Hosts)
        {
            var state = snapshots[host.Key].State;
            MountState[] allowed = host.Mode switch
            {
                MountMode.None => [MountState.Disabled],
                _ when !Probe.Answers(host.Hostname) => [MountState.Unreachable],
                MountMode.OnDemand => [MountState.Ready, MountState.Mounted],
                _ when undecided?.Contains(host.Key) == true => [MountState.Ready, MountState.Mounted],
                _ => parked?.Contains(host.Key) == true ? [MountState.Ready] : [MountState.Mounted],
            };
            Assert.True(allowed.Contains(state), Explain($"{host.Key} is {state}, expected {string.Join(" or ", allowed)}"));
            var shown = up.GetValueOrDefault(host.Key);
            var wanted = state == MountState.Mounted ? new WorldMount(host.Key, host.Drive!, host.Fs, host.Hostname) : null;
            Assert.True(shown == wanted, Explain($"{host.Key}: the drive is {shown?.ToString() ?? "down"}, expected {wanted?.ToString() ?? "down"}"));
        }
    }

    /// <summary>
    /// Ten minutes in which nothing happens: no mount, no unmount, no transition, and one probe loop per host.
    /// A second timer left behind by an earlier event shows up as twice the probes (ARCHITECTURE section 4,
    /// rules 3, 3a and 10: every 60 s, and every 300 s for the deep one).
    /// </summary>
    public async Task AssertQuietForTenMinutesAsync()
    {
        var from = Tape.Count;
        var newest = Supervisor.GetTransitionHistory().FirstOrDefault();
        await PassAsync(TimeSpan.FromMinutes(10));

        Assert.True(Sent(Happened.MountSent, since: from) == 0, Explain($"a mount was sent with nothing to do (since {from})"));
        Assert.True(Sent(Happened.Unmount, since: from) == 0, Explain($"an unmount was sent with nothing to do (since {from})"));
        Assert.True(Equals(newest, Supervisor.GetTransitionHistory().FirstOrDefault()), Explain($"a transition with nothing to do (since {from})"));
        foreach (var host in Hosts.Where(h => Probe.Answers(h.Hostname)))
        {
            var mounted = State(host.Key) == MountState.Mounted;
            var shallow = mounted || host.Mode == MountMode.Persistent ? 10 : 0;
            var sent = Sent(Happened.ShallowProbe, host.Key, from);
            Assert.True(sent == shallow, Explain($"{host.Key}: {sent} shallow probes in ten minutes, expected {shallow}"));
            var deep = Sent(Happened.MountedProbe, host.Key, from);
            Assert.True(deep == (mounted ? 2 : 0), Explain($"{host.Key}: {deep} deep probes of the mount in ten minutes"));
        }
    }

    public string Explain(string problem) => string.Join(
        Environment.NewLine,
        [
            problem,
            "--- tape ---",
            Tape.Dump(),
            "--- transitions ---",
            .. Supervisor.GetTransitionHistory().Reverse().Select(t => $"{t.TimestampUtc:HH:mm:ss} {t.HostKey} {t.From} -> {t.To} {t.DrainCause} ({t.Trigger})"),
            "--- hosts ---",
            .. Supervisor.GetSnapshot().Select(s => $"{s.HostKey} {s.State} {s.Drive} parked={s.UserParked}"),
            $"--- up: {Up}",
        ]);

    public async ValueTask DisposeAsync()
    {
        Checkpoints.ReleaseAll();
        await shutdown.CancelAsync();
        await Task.WhenAny(loop).WaitAsync(Guard);
        await Supervisor.DisposeAsync();
        shutdown.Dispose();
    }

    // ------------------------------------------------------------------------------------------

    private void Provision(IEnumerable<HostSpec> hosts)
    {
        foreach (var host in HostSpec.Parse(hosts).Hosts.Values)
        {
            Assert.True(Rclone.EnsureRemoteAsync(host, CancellationToken.None).IsCompletedSuccessfully);
        }
    }

    /// <param name="stuck">rcd was already refusing to let go of the drive. If its host had been draining for a while,
    /// the suspend leaves it to its own retry (rule 5), so the unmount may still be to come.</param>
    private void AssertUnmountedNext(IReadOnlyList<TapeEntry> entries, int suspend, WorldMount mount, bool stuck)
    {
        var next = entries.Skip(suspend + 1).FirstOrDefault(e => e.What switch
        {
            Happened.Unmount or Happened.MountSent => string.Equals(e.Drive, mount.Drive, StringComparison.OrdinalIgnoreCase),
            Happened.ShallowProbe or Happened.DeepProbe or Happened.MountedProbe => e.Host == mount.Host && e.StartedAt > suspend,
            _ => false,
        });
        Assert.True(
            next?.What == Happened.Unmount || (stuck && next is null),
            Explain($"{mount.Drive} was up at the suspend ({suspend}); its unmount had to come next, got: {next?.ToString() ?? "nothing"}"));
    }

    private void AssertFreshlyProbed(IReadOnlyList<TapeEntry> entries, TapeEntry mount, int lastWake)
    {
        var ofHost = entries.Take(mount.Index).Where(e => e.Host == mount.Host).ToList();
        var since = Math.Max(lastWake, ofHost.LastOrDefault(e => e.What == Happened.MountSent)?.Index ?? -1);
        var shallow = ofHost.LastOrDefault(e => e.What == Happened.ShallowProbe);
        var deep = ofHost.LastOrDefault(e => e.What == Happened.DeepProbe);
        Assert.True(shallow is { Ok: true } && shallow.StartedAt > since, Explain($"no shallow probe passed since {since} (I1): {mount}"));
        Assert.True(
            deep is { Ok: true } && deep.StartedAt > since && deep.Index > shallow.Index,
            Explain($"no deep probe passed since {since} (I1): {mount}"));
    }

    /// <summary>The configs the supervisor may be working from at <paramref name="at"/>: the last one it has
    /// applied, and any raised since that is still on its way.</summary>
    private void AssertWanted(TapeEntry entry, int at)
    {
        int known;
        lock (applied)
        {
            known = applied.LastOrDefault(a => a.Index <= at).Edit;
        }

        var wanted = raised.Skip(known).Where(r => r.Index < at)
            .SelectMany(r => r.Hosts)
            .Any(h => h.Key == entry.Host && h.Mode != MountMode.None && (entry.Drive is null || h.Drive == entry.Drive));
        Assert.True(wanted, Explain($"for a host that is removed, off, or elsewhere: {entry}"));
    }

    private void AssertSame(string what, IEnumerable<string> expected, IEnumerable<string> actual) => Assert.True(
        expected.Order(StringComparer.Ordinal).SequenceEqual(actual.Order(StringComparer.Ordinal)),
        Explain($"{what}: expected [{string.Join("; ", expected)}], got [{string.Join("; ", actual)}]"));
}
