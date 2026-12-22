using Bosun.Configuration;
using Bosun.Probe;
using Bosun.Rclone;
using Bosun.Rclone.Process;
using Bosun.Tests.Rclone.Fakes;
using Bosun.Tests.Rclone.Process.Fakes;

namespace Bosun.Tests.Hosting.Independent.StartupWindow;

/// <summary>What a launch of rclone does.</summary>
internal enum RcdLaunch
{
    Succeed,
    Fail,
    ExecutableMissing,
}

/// <param name="Host">The key of the host whose remote is mounted.</param>
/// <param name="Hostname">The machine the remote pointed at when it was mounted: whose files the drive shows.</param>
internal sealed record WorldMount(string Host, string Drive, string Fs, string Hostname);

/// <summary>
/// <c>rclone rcd</c> as far as Bosun can see it. The process, its remotes and its mounts live and die
/// together: a new process starts with neither (docs/ARCHITECTURE.md section 6), so a remote that was
/// never provisioned again, or a mount the supervisor only believes in, shows up as a failure here
/// instead of passing by accident. Nothing is spawned and no drive exists: it is two dictionaries.
/// </summary>
internal sealed class WorldRclone(Tape tape, Checkpoints checkpoints) : IRcloneClient, IRcloneProcessLauncher, IRcloneRemoteProvisioner
{
    private readonly object gate = new();
    private readonly Dictionary<string, string> remotes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WorldMount> table = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<WorldMount> survivors = [];
    private readonly List<string> violations = [];
    private readonly Dictionary<string, int> refusals = new(StringComparer.Ordinal);
    private readonly HashSet<string> stuck = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> unmounting = new(StringComparer.OrdinalIgnoreCase);
    private FakeRcloneProcessHandle? live;
    private int generation;

    /// <summary>What the next launches do.</summary>
    public RcdLaunch Launches { get; set; } = RcdLaunch.Succeed;

    public bool Alive
    {
        get
        {
            lock (gate)
            {
                return live is not null;
            }
        }
    }

    public IReadOnlyList<WorldMount> Mounts
    {
        get
        {
            lock (gate)
            {
                return table.Values.OrderBy(m => m.Drive, StringComparer.Ordinal).ToList();
            }
        }
    }

    public IReadOnlyList<string> Violations
    {
        get
        {
            lock (gate)
            {
                return violations.ToList();
            }
        }
    }

    /// <summary>A mount the first rcd already has when the supervisor asks (crash recovery).</summary>
    public void SurviveFromAnEarlierRun(HostSpec host) =>
        survivors.Add(new WorldMount(host.Key, host.Drive!, host.Fs, host.Hostname));

    /// <summary>Writes a suspend on the tape and says, for that very moment, which mounts still need an unmount: the
    /// ones that are up and whose unmount rcd is not already working on. One step, because the supervisor runs
    /// meanwhile: a drive looked at before the entry is written can have had its unmount in between.</summary>
    public IReadOnlyList<WorldMount> RecordSuspend()
    {
        lock (gate)
        {
            tape.Record(Happened.Suspend);
            return [.. table.Values.Where(m => !unmounting.Contains(m.Drive))];
        }
    }

    /// <summary>The next <paramref name="times"/> <c>mount/mount</c> calls for the host are answered with an error;
    /// zero ends it.</summary>
    public void RefuseMounts(string hostKey, int times)
    {
        lock (gate)
        {
            refusals[hostKey] = times;
        }
    }

    /// <summary>From now on rcd says yes to an unmount of <paramref name="drive"/> and goes on listing it.</summary>
    public void Stick(string drive)
    {
        lock (gate)
        {
            stuck.Add(drive);
        }
    }

    public void UnstickAll()
    {
        lock (gate)
        {
            stuck.Clear();
        }
    }

    public bool IsStuck(string drive)
    {
        lock (gate)
        {
            return stuck.Contains(drive);
        }
    }

    /// <summary>A mount of another host appears at <paramref name="drive"/>, a letter that is free.</summary>
    public void Take(string drive, HostSpec by)
    {
        lock (gate)
        {
            table.Add(drive, new WorldMount(by.Key, drive, by.Fs, by.Hostname));
        }
    }

    /// <summary>The mount at <paramref name="drive"/> goes away without anybody asking. With
    /// <paramref name="servedInstead"/> the letter shows that host's files from now on, behind Bosun's back.</summary>
    /// <returns>False, and nothing happens, when nothing is mounted there.</returns>
    public bool Replace(string drive, HostSpec? servedInstead)
    {
        lock (gate)
        {
            if (!table.Remove(drive))
            {
                return false;
            }

            if (servedInstead is not null)
            {
                table[drive] = new WorldMount(servedInstead.Key, drive, servedInstead.Fs, servedInstead.Hostname);
            }

            return true;
        }
    }

    /// <summary>Where the remote of <paramref name="hostKey"/> points in the rcd that is running now.</summary>
    public string? RemoteHostname(string hostKey)
    {
        lock (gate)
        {
            return live is not null && remotes.TryGetValue(hostKey, out var hostname) ? hostname : null;
        }
    }

    /// <summary>The process dies on its own.</summary>
    public void Crash()
    {
        FakeRcloneProcessHandle handle;
        lock (gate)
        {
            handle = live ?? throw new InvalidOperationException("no rcd is running");
        }

        handle.SimulateExit(1);
    }

    // ---- IRcloneProcessLauncher -----------------------------------------------------------

    public IRcloneProcessHandle Start(RcloneProcessStartInfo startInfo)
    {
        switch (Launches)
        {
            case RcdLaunch.Fail:
                throw new RcloneProcessLaunchException("rclone", new InvalidOperationException("scripted launch failure"));
            case RcdLaunch.ExecutableMissing:
                throw new RcloneExecutableNotFoundException("rclone", new InvalidOperationException("scripted missing executable"));
        }

        var handle = new FakeRcloneProcessHandle();
        int mine;
        lock (gate)
        {
            live = handle;
            mine = ++generation;
            remotes.Clear();
            table.Clear();
            foreach (var mount in survivors)
            {
                table[mount.Drive] = mount;
            }

            survivors.Clear();
        }

        tape.Record(Happened.RcdLaunched);

        // Subscribed before anyone else gets the handle, so the mounts are gone by the time Bosun hears.
        handle.Exited += (_, _) =>
        {
            lock (gate)
            {
                if (generation != mine)
                {
                    return;
                }

                live = null;
                remotes.Clear();
                table.Clear();
            }

            tape.Record(Happened.RcdExited);
        };
        return handle;
    }

    // ---- IRcloneRemoteProvisioner ---------------------------------------------------------

    public async Task EnsureRemoteAsync(HostConfig host, CancellationToken cancellationToken)
    {
        int sentTo;
        lock (gate)
        {
            tape.Record(Happened.Provision, host.Key);
            sentTo = generation;
        }

        await checkpoints.PassAsync($"provision:{host.Key}", cancellationToken).ConfigureAwait(false);
        lock (gate)
        {
            // The process the call went to is gone: the caller sees a broken connection, and the rcd that
            // replaced it was not told anything.
            if (live is null || generation != sentTo)
            {
                throw Refused();
            }

            remotes[host.Key] = host.Hostname;
        }
    }

    public async Task EnsureAllRemotesAsync(BosunConfig config, CancellationToken cancellationToken)
    {
        foreach (var host in config.Hosts.Values)
        {
            await EnsureRemoteAsync(host, cancellationToken).ConfigureAwait(false);
        }
    }

    // ---- IRcloneClient --------------------------------------------------------------------

    public async Task<RcloneMountResult> MountAsync(RcloneMountRequest request, CancellationToken cancellationToken)
    {
        var host = HostOf(request.Fs);
        int sentTo;
        lock (gate)
        {
            tape.Record(Happened.MountSent, host, request.MountPoint);
            if (table.ContainsKey(request.MountPoint))
            {
                violations.Add($"mount/mount sent for {request.MountPoint} while a mount is still up there");
            }

            ThrowIfDead();
            sentTo = generation;
        }

        try
        {
            await checkpoints.PassAsync($"mount:{host}", cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // rcd ignores the caller giving up (ARCHITECTURE section 4): the mount is made anyway.
            Complete(request, sentTo);
            throw;
        }

        lock (gate)
        {
            if (refusals.GetValueOrDefault(host) > 0)
            {
                refusals[host]--;
                throw new RcloneRcException("mount/mount", 500, "scripted refusal");
            }
        }

        if (!Complete(request, sentTo))
        {
            throw new HttpRequestException("rcd went away during mount/mount, or has no such remote");
        }

        return new RcloneMountResult { MountPoint = request.MountPoint };
    }

    public async Task UnmountAsync(string mountPoint, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            tape.Record(Happened.Unmount, table.GetValueOrDefault(mountPoint)?.Host, mountPoint);
            unmounting.Add(mountPoint);
        }

        try
        {
            await checkpoints.PassAsync($"unmount:{mountPoint}", cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (gate)
            {
                unmounting.Remove(mountPoint);
            }

            throw;
        }

        lock (gate)
        {
            unmounting.Remove(mountPoint);
            ThrowIfDead();

            // What rcd answers for a letter it does not hold; the supervisor may not take it as proof.
            if (!stuck.Contains(mountPoint) && !table.Remove(mountPoint))
            {
                throw new InvalidOperationException($"mount not found: {mountPoint}");
            }
        }
    }

    public async Task<IReadOnlyList<RcloneMountInfo>> ListMountsAsync(CancellationToken cancellationToken)
    {
        await checkpoints.PassAsync("list", cancellationToken).ConfigureAwait(false);
        lock (gate)
        {
            ThrowIfDead();
            return Infos();
        }
    }

    public Task<RcloneVersionInfo> GetVersionAsync(CancellationToken cancellationToken) =>
        WhenAlive(() => new RcloneVersionInfo { Version = "v1.75.0-world" });

    public Task NoopAuthAsync(CancellationToken cancellationToken) => WhenAlive(() => true);

    public Task CreateConfigAsync(
        string remoteName, string type, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken) =>
        WhenAlive(() => true);

    public Task<IReadOnlyDictionary<string, string>?> GetConfigAsync(string remoteName, CancellationToken cancellationToken) =>
        WhenAlive(() => (IReadOnlyDictionary<string, string>?)null);

    public Task<IReadOnlyList<RcloneListItem>> ListAsync(string fs, string remote, CancellationToken cancellationToken) =>
        WhenAlive(() => (IReadOnlyList<RcloneListItem>)[]);

    public Task<IReadOnlyList<string>> ListVfsAsync(CancellationToken cancellationToken) =>
        WhenAlive(() => IdleVfs.NamesFor(Infos()));

    public Task<RcloneVfsStats> GetVfsStatsAsync(string fs, CancellationToken cancellationToken) =>
        WhenAlive(() => IdleVfs.Stats());

    public Task<IReadOnlyList<RcloneVfsQueueItem>> GetVfsQueueAsync(string fs, CancellationToken cancellationToken) =>
        WhenAlive(() => IdleVfs.EmptyQueue);

    public Task RefreshVfsAsync(string fs, CancellationToken cancellationToken) => WhenAlive(() => true);

    private bool Complete(RcloneMountRequest request, int sentTo)
    {
        lock (gate)
        {
            var host = HostOf(request.Fs);
            if (live is null || generation != sentTo || !remotes.TryGetValue(host, out var hostname))
            {
                return false;
            }

            table[request.MountPoint] = new WorldMount(host, request.MountPoint, request.Fs, hostname);
            tape.Record(Happened.MountDone, host, request.MountPoint);
            return true;
        }
    }

    private List<RcloneMountInfo> Infos() =>
        table.Values.Select(m => new RcloneMountInfo { Fs = m.Fs, MountPoint = m.Drive }).ToList();

    private Task<T> WhenAlive<T>(Func<T> answer)
    {
        lock (gate)
        {
            return live is null ? Task.FromException<T>(Refused()) : Task.FromResult(answer());
        }
    }

    private void ThrowIfDead()
    {
        if (live is null)
        {
            throw Refused();
        }
    }

    private static HttpRequestException Refused() =>
        new(HttpRequestError.ConnectionError, "no rcd is listening");

    /// <summary><c>bosun-nas:/srv/share</c> to <c>nas</c>.</summary>
    private static string HostOf(string fs) => fs["bosun-".Length..fs.IndexOf(':', StringComparison.Ordinal)];
}

/// <summary>Shallow: does the hostname answer. Deep: does the remote rcd holds NOW lead to a machine that
/// answers. The second therefore fails against a dead rcd, and against one whose remotes are missing.</summary>
internal sealed class WorldProbe(Tape tape, Checkpoints checkpoints, WorldRclone rclone) : IProbe
{
    private readonly object gate = new();
    private readonly HashSet<string> dark = new(StringComparer.OrdinalIgnoreCase);

    public void SetReachable(string hostname, bool reachable)
    {
        lock (gate)
        {
            _ = reachable ? dark.Remove(hostname) : dark.Add(hostname);
        }
    }

    public bool Answers(string hostname)
    {
        lock (gate)
        {
            return !dark.Contains(hostname);
        }
    }

    public async Task<ShallowProbeResult> ProbeShallowAsync(
        string hostname, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var key = hostname.Split('.')[0];
        var startedAt = tape.Count;
        var outcome = !await PassAsync($"shallow:{key}", cancellationToken).ConfigureAwait(false) ? ShallowProbeOutcome.Cancelled
            : Answers(hostname) ? ShallowProbeOutcome.Success
            : ShallowProbeOutcome.Timeout;
        tape.Record(Happened.ShallowProbe, key, ok: outcome == ShallowProbeOutcome.Success, startedAt: startedAt);
        return new ShallowProbeResult { Outcome = outcome, Elapsed = TimeSpan.Zero };
    }

    public async Task<DeepProbeResult> ProbeDeepAsync(string hostKey, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var startedAt = tape.Count;
        var outcome = !await PassAsync($"deep:{hostKey}", cancellationToken).ConfigureAwait(false) ? DeepProbeOutcome.Cancelled
            : rclone.RemoteHostname(hostKey) is { } hostname && Answers(hostname) ? DeepProbeOutcome.Success
            : DeepProbeOutcome.Failed;
        tape.Record(Happened.DeepProbe, hostKey, ok: outcome == DeepProbeOutcome.Success, startedAt: startedAt);
        return Deep(outcome);
    }

    public Task<DeepProbeResult> ProbeMountedAsync(string hostKey, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var ok = rclone.Mounts.Any(m => m.Host == hostKey && Answers(m.Hostname));
        tape.Record(Happened.MountedProbe, hostKey, ok: ok);
        return Task.FromResult(Deep(ok ? DeepProbeOutcome.Success : DeepProbeOutcome.Failed));
    }

    private static DeepProbeResult Deep(DeepProbeOutcome outcome) => new()
    {
        Outcome = outcome,
        Elapsed = TimeSpan.Zero,
        Detail = outcome == DeepProbeOutcome.Success ? null : "the remote did not answer",
    };

    /// <summary>False when the caller gave up first. A probe reports that; it never throws.</summary>
    private async Task<bool> PassAsync(string point, CancellationToken cancellationToken)
    {
        try
        {
            await checkpoints.PassAsync(point, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}

/// <summary>One host of a test configuration. Its hostname is <c>key.site.example.com</c>, so an edit that
/// moves it to another machine changes <paramref name="Site"/> and a probe can still name the host.</summary>
internal sealed record HostSpec(string Key, MountMode Mode, string? Drive, string Site = "a", string RemotePath = "/srv/share", string? DisplayName = null)
{
    public string Hostname => $"{Key}.{Site}.example.com";

    public string Fs => $"bosun-{Key}:{RemotePath}";

    public static HostSpec Persistent(string key, string drive) => new(key, MountMode.Persistent, drive);

    public static HostSpec OnDemand(string key, string drive) => new(key, MountMode.OnDemand, drive);

    public static HostSpec TerminalOnly(string key) => new(key, MountMode.None, null);

    public string ToToml()
    {
        var mode = Mode switch
        {
            MountMode.Persistent => "persistent",
            MountMode.OnDemand => "on-demand",
            _ => "none",
        };
        var mount = Mode == MountMode.None
            ? ""
            : $"""
               drive                = "{Drive}"
               remote_path          = "{RemotePath}"
               vfs_cache_mode       = "writes"
               network_mode         = true
               idle_unmount_seconds = 0
               """;
        return $"""
            [hosts.{Key}]
            display_name  = "{DisplayName ?? Key}"
            hostname      = "{Hostname}"
            port          = 22
            user          = "someuser"
            identity_file = "C:/fake/identity"

            [hosts.{Key}.mount]
            mode = "{mode}"
            {mount}

            [hosts.{Key}.probe]
            interval_seconds = {(Mode == MountMode.Persistent ? 60 : 0)}
            deep_probe       = true
            """;
    }

    public static BosunConfig Parse(IEnumerable<HostSpec> hosts) =>
        ConfigParser.Parse("[global]\n\n" + string.Join("\n\n", hosts.Select(h => h.ToToml())), "startup-window-spec");
}
