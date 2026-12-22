using System.Globalization;
using Bosun.Probe;
using Bosun.Rclone;
using Bosun.Rclone.Process;
using Bosun.Tests.Rclone.Fakes;
using Bosun.Tests.Rclone.Process.Fakes;

namespace Bosun.Tests.Hosting.Independent.RemoteProvisioning;

/// <param name="Shows">The machine whose files the drive shows: what the remote said when rcd made the mount.</param>
internal sealed record DriveUp(string Key, string Drive, string Fs, Address Shows);

/// <summary>
/// <c>rclone rcd</c> as state, not as a list of expected calls. Remotes live in the process and in
/// <c>rclone.conf</c>; a new process starts with what the file said, which may be an address Bosun has since
/// replaced. A mount serves whatever its remote says at that moment, and <see cref="Mounts"/> remembers it, so
/// "the drive shows the right machine" is read off directly.
/// </summary>
/// <remarks>
/// <para>
/// The client's side of a call and rcd's side are separate, as they are on the wire. A caller that gives up or
/// times out (10 s for the two config calls, on the injected clock) takes nothing back: rcd still applies the
/// request when it gets to it. Points where the next request can be held, for each of <c>get:key</c>,
/// <c>create:key</c> and <c>mount:key</c>: the bare name (received by rcd, not acted on),
/// <c>answer:</c> (acted on, the answer is on its way back) and <c>connect:</c> (sent, not yet accepted by any
/// process, so the process that is up at the release gets it). A process that dies breaks every connection
/// it had accepted.
/// </para>
/// <para>
/// No process is started and no drive exists. Past <see cref="CallLimit"/> calls every call parks until the
/// test ends and <see cref="Runaway"/> is set, so a loop without a wait fails at once and holds no memory.
/// </para>
/// </remarks>
internal sealed class RcdDouble(TimeProvider clock, Gates gates) : IRcloneClient, IRcloneProcessLauncher
{
    public const int CallLimit = 10_000;

    private static readonly TimeSpan ConfigTimeout = TimeSpan.FromSeconds(10);

    private readonly object sync = new();
    private readonly Dictionary<string, Address> file = new(StringComparer.Ordinal);
    private readonly List<string> log = [];
    private readonly Dictionary<string, int> counts = new(StringComparer.Ordinal);
    private readonly List<string> wrong = [];
    private readonly List<DriveUp> history = [];
    private readonly Dictionary<string, string> rejects = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Process? live;
    private int total;

    private sealed class Process
    {
        public Dictionary<string, Address> Remotes { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, DriveUp> Table { get; } = new(StringComparer.OrdinalIgnoreCase);

        public FakeRcloneProcessHandle Handle { get; } = new();

        public TaskCompletionSource Died { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public bool LaunchFails { get; set; }

    /// <summary>Is a mount made now, for this host and showing this machine, one the supervisor asked for? Null
    /// when it is; otherwise what is wrong with it.</summary>
    public Func<string, Address, string?> Judge { get; set; } = (_, _) => null;

    public bool Alive => Read(() => live is not null);

    public bool Runaway => Read(() => total > CallLimit);

    public int Total => Read(() => total);

    /// <summary>A request is on its way through: begun, not finished, and not parked at a hold point.</summary>
    public bool IsBusy => Volatile.Read(ref serving) != gates.Held.Count(g => !g.Point.Contains("deep:", StringComparison.Ordinal) && !g.Point.Contains("shallow:", StringComparison.Ordinal));

    public IReadOnlyList<DriveUp> Up => Read(() => (IReadOnlyList<DriveUp>)(live?.Table.Values.OrderBy(m => m.Drive, StringComparer.Ordinal).ToList() ?? []));

    /// <summary>Every mount made, in order.</summary>
    public IReadOnlyList<DriveUp> Mounts => Read(() => (IReadOnlyList<DriveUp>)history.ToList());

    public IReadOnlyList<string> Wrong => Read(() => (IReadOnlyList<string>)wrong.ToList());

    public int Count(string call) => Read(() => counts.GetValueOrDefault(call));

    public string Dump() => Read(() => string.Join(Environment.NewLine, log));

    /// <summary>What the remote says in the process that is up now.</summary>
    public Address? Remote(string key) => Read(() => live?.Remotes.GetValueOrDefault(key));

    public Address? InFile(string key) => Read(() => file.GetValueOrDefault(key));

    public void WriteFile(string key, Address address) => Read(() => file[key] = address);

    /// <summary>rcd answers <c>config/create</c> for this host with an error, and applies nothing, until told otherwise.</summary>
    public void Reject(string key, string reason) => Read(() => rejects[key] = reason);

    public void Accept(string key) => Read(() => rejects.Remove(key));

    public void AcceptAll() => Read(() =>
    {
        rejects.Clear();
        return true;
    });

    public void Crash() => Read(() => live ?? throw new InvalidOperationException("no rcd is up")).Handle.SimulateExit(1);

    /// <summary>The test is over: nothing parks any more.</summary>
    public void End() => ended.TrySetResult();

    public void Say(string text) => Read(() =>
    {
        log.Add($"{clock.GetUtcNow():HH:mm:ss}  ** {text}");
        return true;
    });

    /// <summary>Counts and logs one call, here or in the probe.</summary>
    public async Task NoteAsync(string call)
    {
        var over = Read(() =>
        {
            total++;
            counts[call] = counts.GetValueOrDefault(call) + 1;
            if (total <= CallLimit)
            {
                log.Add($"{clock.GetUtcNow():HH:mm:ss}  {call}");
            }

            return total > CallLimit;
        });
        if (over)
        {
            await ended.Task.ConfigureAwait(false);
            throw new InvalidOperationException($"more than {CallLimit} calls: something repeats without a wait");
        }
    }

    // ---- the process ----------------------------------------------------------------------

    public IRcloneProcessHandle Start(RcloneProcessStartInfo startInfo)
    {
        if (LaunchFails)
        {
            throw new RcloneProcessLaunchException("rclone", new InvalidOperationException("scripted launch failure"));
        }

        var process = new Process();
        Read(() =>
        {
            foreach (var (key, address) in file)
            {
                process.Remotes[key] = address;
            }

            live = process;
            log.Add($"{clock.GetUtcNow():HH:mm:ss}  rcd up, from file: {string.Join(", ", file.Select(f => $"{f.Key}={Show(f.Value)}"))}");
            return true;
        });

        // First subscriber, so the process is gone before Bosun hears.
        process.Handle.Exited += (_, _) =>
        {
            Read(() =>
            {
                live = ReferenceEquals(live, process) ? null : live;
                log.Add($"{clock.GetUtcNow():HH:mm:ss}  rcd gone");
                return true;
            });
            process.Died.TrySetResult();
        };
        return process.Handle;
    }

    // ---- the calls ------------------------------------------------------------------------

    public async Task<IReadOnlyDictionary<string, string>?> GetConfigAsync(string remoteName, CancellationToken cancellationToken)
    {
        var key = KeyOf(remoteName);
        var address = await CallAsync($"get:{key}", ConfigTimeout, p => p.Remotes.GetValueOrDefault(key), cancellationToken).ConfigureAwait(false);
        return address is null ? null : new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["type"] = "sftp",
            ["host"] = address.Hostname,
            ["port"] = address.Port.ToString(CultureInfo.InvariantCulture),
            ["user"] = address.User,
            ["key_file"] = address.IdentityFile,
            ["known_hosts_file"] = KnownHosts.TestPath,
            ["ask_password"] = "false",
        };
    }

    public Task CreateConfigAsync(
        string remoteName, string type, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken)
    {
        var key = KeyOf(remoteName);
        var address = new Address(
            parameters["host"], int.Parse(parameters["port"], CultureInfo.InvariantCulture), parameters["user"], parameters["key_file"]);
        return CallAsync($"create:{key}", ConfigTimeout, p =>
        {
            if (rejects.TryGetValue(key, out var reason))
            {
                throw new RcloneRcException("config/create", 500, reason);
            }

            p.Remotes[key] = address;
            file[key] = address;
            log.Add($"{clock.GetUtcNow():HH:mm:ss}  {key} now {Show(address)}");
            return true;
        }, cancellationToken);
    }

    public async Task<RcloneMountResult> MountAsync(RcloneMountRequest request, CancellationToken cancellationToken)
    {
        var key = KeyOf(request.Fs[..request.Fs.IndexOf(':', StringComparison.Ordinal)]);
        return await CallAsync($"mount:{key}", TimeSpan.FromSeconds(60), p =>
        {
            if (!p.Remotes.TryGetValue(key, out var shows))
            {
                throw new RcloneRcException("mount/mount", 500, "didn't find section in config file");
            }

            if (p.Table.ContainsKey(request.MountPoint))
            {
                wrong.Add($"{request.MountPoint} was mounted while a mount was still up there");
            }

            if (Judge(key, shows) is { } problem)
            {
                wrong.Add(problem);
            }

            var up = new DriveUp(key, request.MountPoint, request.Fs, shows);
            p.Table[request.MountPoint] = up;
            history.Add(up);
            log.Add($"{clock.GetUtcNow():HH:mm:ss}  {request.MountPoint} shows {Show(shows)}");
            return new RcloneMountResult { MountPoint = request.MountPoint };
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task UnmountAsync(string mountPoint, CancellationToken cancellationToken) => CallAsync(
        $"unmount:{mountPoint}",
        TimeSpan.FromSeconds(30),
        p => p.Table.Remove(mountPoint) ? true : throw new RcloneRcException("mount/unmount", 500, "mount not found"),
        cancellationToken);

    public Task<IReadOnlyList<RcloneMountInfo>> ListMountsAsync(CancellationToken cancellationToken) =>
        QuietlyAsync(p => (IReadOnlyList<RcloneMountInfo>)Infos(p));

    public Task<RcloneVersionInfo> GetVersionAsync(CancellationToken cancellationToken) =>
        QuietlyAsync(_ => new RcloneVersionInfo { Version = "v1.75.0-double" });

    public Task NoopAuthAsync(CancellationToken cancellationToken) => QuietlyAsync(_ => true);

    public Task<IReadOnlyList<RcloneListItem>> ListAsync(string fs, string remote, CancellationToken cancellationToken) =>
        QuietlyAsync(_ => (IReadOnlyList<RcloneListItem>)[]);

    public Task<IReadOnlyList<string>> ListVfsAsync(CancellationToken cancellationToken) =>
        QuietlyAsync(p => IdleVfs.NamesFor(Infos(p)));

    public Task<RcloneVfsStats> GetVfsStatsAsync(string fs, CancellationToken cancellationToken) => QuietlyAsync(_ => IdleVfs.Stats());

    public Task<IReadOnlyList<RcloneVfsQueueItem>> GetVfsQueueAsync(string fs, CancellationToken cancellationToken) =>
        QuietlyAsync(_ => IdleVfs.EmptyQueue);

    public Task RefreshVfsAsync(string fs, CancellationToken cancellationToken) => QuietlyAsync(_ => true);

    // ---------------------------------------------------------------------------------------

    private async Task<T> CallAsync<T>(string call, TimeSpan timeout, Func<Process, T> act, CancellationToken cancellationToken)
    {
        await NoteAsync(call).ConfigureAwait(false);
        var caller = new Caller();
        var served = ServeAsync(call, act, caller);
        try
        {
            return await served.WaitAsync(timeout, clock, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!served.IsCompleted)
        {
            caller.GaveUp = true;
            _ = served.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            foreach (var gate in gates.Held.Where(g => g.Point.EndsWith(call, StringComparison.Ordinal)))
            {
                gate.CallerGaveUpAt ??= clock.GetUtcNow();
            }

            Say($"the caller of {call} gave up: {ex.GetType().Name}");
            if (ex is TimeoutException)
            {
                throw new RcloneRcTimeoutException(call, timeout, ex);
            }

            throw;
        }
    }

    private int serving;

    private sealed class Caller
    {
        private volatile bool gaveUp;

        public bool GaveUp
        {
            get => gaveUp;
            set => gaveUp = value;
        }
    }

    private async Task<T> ServeAsync<T>(string call, Func<Process, T> act, Caller caller)
    {
        Interlocked.Increment(ref serving);
        try
        {
            return await ServeCoreAsync(call, act, caller).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref serving);
        }
    }

    private async Task<T> ServeCoreAsync<T>(string call, Func<Process, T> act, Caller caller)
    {
        await gates.PassAsync($"connect:{call}").ConfigureAwait(false);
        if (caller.GaveUp)
        {
            // It never got a connection, so it never sent anything.
            throw Broken();
        }

        var process = Read(() => live) ?? throw new HttpRequestException(HttpRequestError.ConnectionError, "no rcd is listening");
        await HeldOrDeadAsync(call, process).ConfigureAwait(false);
        var answer = Read(() => ReferenceEquals(live, process) ? act(process) : throw Broken());
        await HeldOrDeadAsync($"answer:{call}", process).ConfigureAwait(false);
        return answer;
    }

    private async Task HeldOrDeadAsync(string point, Process process)
    {
        await gates.PassAsync(point, process.Died.Task).ConfigureAwait(false);
        if (process.Died.Task.IsCompleted)
        {
            throw Broken();
        }
    }

    private async Task<T> QuietlyAsync<T>(Func<Process, T> answer)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        return Read(() => answer(live ?? throw new HttpRequestException(HttpRequestError.ConnectionError, "no rcd is listening")));
    }

    private T Read<T>(Func<T> read)
    {
        lock (sync)
        {
            return read();
        }
    }

    private static List<RcloneMountInfo> Infos(Process process) =>
        process.Table.Values.Select(m => new RcloneMountInfo { Fs = m.Fs, MountPoint = m.Drive }).ToList();

    private static HttpRequestException Broken() => new("the connection to rcd was reset");

    private static string KeyOf(string remoteName) => remoteName["bosun-".Length..];

    public static string Show(Address a) => $"{a.User}@{a.Hostname}:{a.Port} ({a.IdentityFile})";
}

internal sealed class KnownHosts : IKnownHostsFileLocator
{
    public const string TestPath = "/fake/known_hosts";

    public string Path => TestPath;
}

/// <summary>Shallow: does the machine answer. Deep: does the remote rcd holds now lead to one that answers.
/// Points: <c>shallow:key</c> and <c>deep:key</c>. A probe held longer than its timeout reports a timeout.</summary>
internal sealed class MachineProbe(TimeProvider clock, Gates gates, RcdDouble rcd) : IProbe
{
    private readonly object sync = new();
    private readonly HashSet<string> dark = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Hostname, int Port)> asked = new(StringComparer.Ordinal);

    public void SetReachable(string hostname, bool reachable)
    {
        lock (sync)
        {
            _ = reachable ? dark.Remove(hostname) : dark.Add(hostname);
        }
    }

    public void LightAll()
    {
        lock (sync)
        {
            dark.Clear();
        }
    }

    public bool Answers(string hostname)
    {
        lock (sync)
        {
            return !dark.Contains(hostname);
        }
    }

    /// <summary>The machine the supervisor last asked about for this host: the definition it holds.</summary>
    public (string Hostname, int Port)? LastAsked(string key)
    {
        lock (sync)
        {
            return asked.TryGetValue(key, out var machine) ? machine : null;
        }
    }

    public async Task<ShallowProbeResult> ProbeShallowAsync(
        string hostname, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var key = hostname.Split('.')[0];
        lock (sync)
        {
            asked[key] = (hostname, port);
        }

        await rcd.NoteAsync($"shallow:{key}").ConfigureAwait(false);
        var outcome = await WaitAsync($"shallow:{key}", timeout, cancellationToken).ConfigureAwait(false) switch
        {
            DeepProbeOutcome.Cancelled => ShallowProbeOutcome.Cancelled,
            DeepProbeOutcome.Timeout => ShallowProbeOutcome.Timeout,
            _ => Answers(hostname) ? ShallowProbeOutcome.Success : ShallowProbeOutcome.Timeout,
        };
        return new ShallowProbeResult { Outcome = outcome, Elapsed = TimeSpan.Zero };
    }

    public async Task<DeepProbeResult> ProbeDeepAsync(string hostKey, TimeSpan timeout, CancellationToken cancellationToken)
    {
        await rcd.NoteAsync($"deep:{hostKey}").ConfigureAwait(false);
        var outcome = await WaitAsync($"deep:{hostKey}", timeout, cancellationToken).ConfigureAwait(false);
        if (outcome == DeepProbeOutcome.Success && !(rcd.Remote(hostKey) is { } remote && Answers(remote.Hostname)))
        {
            outcome = DeepProbeOutcome.Failed;
        }

        return Result(outcome);
    }

    public async Task<DeepProbeResult> ProbeMountedAsync(string hostKey, TimeSpan timeout, CancellationToken cancellationToken)
    {
        await rcd.NoteAsync($"mounted:{hostKey}").ConfigureAwait(false);
        return Result(rcd.Up.Any(m => m.Key == hostKey && Answers(m.Shows.Hostname)) ? DeepProbeOutcome.Success : DeepProbeOutcome.Failed);
    }

    private async Task<DeepProbeOutcome> WaitAsync(string point, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await gates.PassAsync(point).WaitAsync(timeout, clock, cancellationToken).ConfigureAwait(false);
            return DeepProbeOutcome.Success;
        }
        catch (TimeoutException)
        {
            return DeepProbeOutcome.Timeout;
        }
        catch (OperationCanceledException)
        {
            return DeepProbeOutcome.Cancelled;
        }
    }

    private static DeepProbeResult Result(DeepProbeOutcome outcome) => new()
    {
        Outcome = outcome,
        Elapsed = TimeSpan.Zero,
        Detail = outcome == DeepProbeOutcome.Success ? null : "the remote did not answer",
    };
}
