using Bosun.Configuration;
using Bosun.Supervisor;

namespace Bosun.Tests.Hosting.Independent.RemoteProvisioning;

/// <summary>These tests count threads' work as settled when nothing changes any more, so they run alone.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RemoteProvisioningCollection
{
    public const string Name = "bs-dh6n remote provisioning (independent)";
}

/// <summary>The four fields a remote is made from: which machine, and as whom.</summary>
internal sealed record Address(string Hostname, int Port = 22, string User = "someuser", string IdentityFile = "C:/fake/identity")
{
    public RemoteDefinition ToDefinition() => new(Hostname, Port, User, IdentityFile);
}

/// <summary>One host of a test configuration. Its hostname is <c>key.site.example.com</c>, so an edit that
/// moves it to another machine changes the site and a probe can still name the host.</summary>
internal sealed record Machine(string Key, MountMode Mode, string? Drive, Address At, string Path = "/srv/share")
{
    public static Machine Persistent(string key, string drive, string site = "a") =>
        new(key, MountMode.Persistent, drive, new Address($"{key}.{site}.example.com"));

    public static Machine OnDemand(string key, string drive, string site = "a") =>
        new(key, MountMode.OnDemand, drive, new Address($"{key}.{site}.example.com"));

    /// <summary>The same host on another machine: same key, same drive, same remote name.</summary>
    public Machine MovedTo(string site) => this with { At = At with { Hostname = $"{Key}.{site}.example.com" } };

    public static BosunConfig Config(params Machine[] machines) => ConfigParser.Parse(
        "[global]\nbackoff_seconds = [5, 15, 30, 60, 300]\n\n" + string.Join("\n\n", machines.Select(m => m.ToToml())),
        "remote-provisioning-spec");

    private string ToToml() => $"""
        [hosts.{Key}]
        display_name  = "{Key}"
        hostname      = "{At.Hostname}"
        port          = {At.Port}
        user          = "{At.User}"
        identity_file = "{At.IdentityFile}"

        [hosts.{Key}.mount]
        mode                 = "{(Mode == MountMode.Persistent ? "persistent" : "on-demand")}"
        drive                = "{Drive}"
        remote_path          = "{Path}"
        vfs_cache_mode       = "writes"
        network_mode         = true
        idle_unmount_seconds = 0

        [hosts.{Key}.probe]
        interval_seconds = {(Mode == MountMode.Persistent ? 60 : 0)}
        deep_probe       = true
        """;
}

/// <summary>Named places in the doubles where a call can be held, each by the next call to reach it.</summary>
internal sealed class Gates
{
    private readonly object sync = new();
    private readonly Dictionary<string, Gate> armed = new(StringComparer.Ordinal);
    private readonly List<Gate> held = [];
    private bool open;

    public Gate Arm(string point)
    {
        lock (sync)
        {
            var gate = new Gate(this, point);
            armed[point] = gate;
            return gate;
        }
    }

    /// <summary>By point, then by arrival: two hosts' calls arrive on two threads, and a script that picks one by
    /// number must pick the same one every time.</summary>
    public IReadOnlyList<Gate> Held
    {
        get
        {
            lock (sync)
            {
                return held.OrderBy(g => g.Point, StringComparer.Ordinal).ToList();
            }
        }
    }

    /// <summary>Passes the hold point, or leaves it when <paramref name="end"/> comes first.</summary>
    public async Task PassAsync(string point, Task end)
    {
        var pass = PassAsync(point, out var gate);
        if (await Task.WhenAny(pass, end).ConfigureAwait(false) != pass)
        {
            gate?.Release();
        }
    }

    public Task PassAsync(string point) => PassAsync(point, out _);

    private Task PassAsync(string point, out Gate? gate)
    {
        gate = null;
        lock (sync)
        {
            if (open || !armed.Remove(point, out gate))
            {
                return Task.CompletedTask;
            }

            held.Add(gate);
        }

        return gate.EnterAsync();
    }

    public void Disarm()
    {
        lock (sync)
        {
            armed.Clear();
        }
    }

    /// <summary>Lets everything through that is held or armed; with <paramref name="forGood"/>, everything after it too.</summary>
    public void ReleaseAll(bool forGood = false)
    {
        List<Gate> all;
        lock (sync)
        {
            open |= forGood;
            all = [.. armed.Values, .. held];
            armed.Clear();
        }

        all.ForEach(g => g.Release());
    }

    internal void Left(Gate gate)
    {
        lock (sync)
        {
            held.Remove(gate);
            if (armed.TryGetValue(gate.Point, out var current) && ReferenceEquals(current, gate))
            {
                armed.Remove(gate.Point);
            }
        }
    }
}

internal sealed class Gate(Gates owner, string point)
{
    private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Point { get; } = point;

    public bool IsEntered => entered.Task.IsCompleted;

    /// <summary>When the caller of the held request stopped waiting for it, if it has.</summary>
    public DateTimeOffset? CallerGaveUpAt { get; set; }

    public void Release()
    {
        owner.Left(this);
        released.TrySetResult();
    }

    internal Task EnterAsync()
    {
        entered.TrySetResult();
        return released.Task;
    }
}
