using Bosun.Configuration;

namespace Bosun.Supervisor;

/// <summary>
/// The part of a host's definition that is written into its rclone remote
/// (<c>RcloneRemoteProvisioner.BuildParameters</c>): where the remote connects and as whom. Two hosts
/// with equal definitions can share a remote's contents; a host whose definition differs from the one the
/// remote was written for would mount somebody else's files.
/// </summary>
/// <remarks>Deliberately the same four fields <c>MountSupervisor.IsMountAffectingChange</c> compares, so
/// "the remote must be rewritten" and "a live mount must be drained" never disagree about what counts as a
/// change of connection details. <c>known_hosts_file</c> is not part of it: it is the same for every host
/// and for the life of the process.</remarks>
public sealed record RemoteDefinition(string Hostname, int Port, string User, string IdentityFile)
{
    public static RemoteDefinition Of(HostConfig host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return new RemoteDefinition(host.Hostname, host.Port, host.User, host.IdentityFile);
    }
}

/// <summary>
/// What is known, right now, about each host's <c>bosun-&lt;key&gt;</c> remote in the running rcd (bs-dh6n,
/// ADR-012's amendment of 2026-12-21). Written by whoever provisions remotes
/// (<c>StartupOrchestrator</c>'s provisioning coordinator); read by <see cref="MountSupervisor"/>, which
/// will not mount a host through a remote that is not <b>known to match the definition the supervisor is
/// using for that host</b>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a shared object and not a supervisor command.</b> A command takes effect when the supervisor's
/// channel reaches it, which can be after a start that is still probing hosts one by one. A verdict that
/// is only visible then is a verdict that can be stale at exactly the moment a mount is decided: the
/// remote was rewritten, the supervisor still believes the old verdict, and it mounts. Here a write is
/// visible to the next gate check on any thread, including the check the supervisor makes right before
/// <c>mount/mount</c>.
/// </para>
/// <para>
/// <b>Fail closed.</b> A host with no entry is not known to match. An entry is unknown (<see cref="MarkUnknown"/>)
/// from the moment a call that may rewrite the remote is about to be sent until it returns, so a call that
/// is abandoned half way leaves the host refused, not trusted. The whole ledger is cleared
/// (<see cref="Clear"/>) when rcd is not healthy: a restarted rcd has none of the remotes
/// (docs/ARCHITECTURE.md section 6).
/// </para>
/// <para>
/// <b>Opt in.</b> A <see cref="MountSupervisor"/> that was never given a ledger
/// (<see cref="MountSupervisor.AttachRemoteLedger"/>) does not check remotes, which is every test of the
/// state machine on its own. <c>StartupOrchestrator</c> attaches one before it queues the supervisor's
/// start, so in the running application every mount is checked.
/// </para>
/// Thread-safe. <see cref="Changed"/> is raised outside the ledger's own lock, so a handler may read the
/// ledger; it must not block, and the supervisor's only queues work.
/// </remarks>
public sealed class RemoteLedger
{
    private readonly object gate = new();
    private readonly Func<bool> rcdUp;
    private Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    /// <param name="rcdUp">True while rcd is healthy. While it is not, the ledger has nothing to add: the
    /// remotes went with the process, a process that is not there mounts nothing, and the mounting-availability
    /// gate (which may still be on its way to the supervisor behind a long start, ADR-012's amendment, gap 1)
    /// is what refuses. The refusal applies the moment rcd answers again, before it has its remotes. Defaults
    /// to "always up", for a ledger used on its own.</param>
    public RemoteLedger(Func<bool>? rcdUp = null)
    {
        this.rcdUp = rcdUp ?? (() => true);
    }

    private sealed record Entry(RemoteDefinition? Definition, string? Failure);

    /// <summary>Raised after a change that can OPEN a gate (a host became known to match). The supervisor
    /// uses it to mount the persistent hosts that were waiting for it.</summary>
    public event Action? Changed;

    /// <summary>
    /// Null when the remote of <paramref name="hostKey"/> is known to match <paramref name="wanted"/>;
    /// otherwise a sentence saying why not, for a log line or a refused click.
    /// </summary>
    public string? RefusalFor(string hostKey, RemoteDefinition wanted)
    {
        return rcdUp() ? Refusal(hostKey, wanted) : null;
    }

    private string? Refusal(string hostKey, RemoteDefinition wanted)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        Entry? entry;
        lock (gate)
        {
            entries.TryGetValue(hostKey, out entry);
        }

        if (entry is null)
        {
            return "its rclone remote has not been confirmed for the current definition yet";
        }

        if (entry.Failure is not null)
        {
            return entry.Definition == wanted
                ? $"its rclone remote could not be set up: {entry.Failure}"
                : "its rclone remote is out of date and could not be updated yet";
        }

        return entry.Definition == wanted
            ? null
            : "its rclone remote is out of date and is being updated";
    }

    /// <summary>True when the remote of <paramref name="hostKey"/> is recorded as matching
    /// <paramref name="wanted"/>, whether or not rcd is up right now (the provisioning path's question; the
    /// supervisor asks <see cref="RefusalFor"/>).</summary>
    public bool IsProvisioned(string hostKey, RemoteDefinition wanted) => Refusal(hostKey, wanted) is null;

    /// <summary>A call that may rewrite the remote is about to be sent: until <see cref="MarkProvisioned"/>
    /// or <see cref="MarkFailed"/> says otherwise, nothing is known about it.</summary>
    public void MarkUnknown(string hostKey)
    {
        lock (gate)
        {
            Replace(hostKey, null);
        }
    }

    /// <summary>The remote of <paramref name="hostKey"/> now holds <paramref name="definition"/>.</summary>
    public void MarkProvisioned(string hostKey, RemoteDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var changed = false;
        lock (gate)
        {
            changed = !(entries.TryGetValue(hostKey, out var before) && before.Failure is null && before.Definition == definition);
            Replace(hostKey, new Entry(definition, null));
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    /// <summary>The call to make the remote of <paramref name="hostKey"/> hold <paramref name="definition"/>
    /// failed, so nothing is known about what it holds.</summary>
    public void MarkFailed(string hostKey, RemoteDefinition definition, string reason)
    {
        ArgumentNullException.ThrowIfNull(definition);
        lock (gate)
        {
            Replace(hostKey, new Entry(definition, string.IsNullOrWhiteSpace(reason) ? "unknown error" : reason));
        }
    }

    /// <summary>Drops every host not in <paramref name="liveKeys"/> (a host removed from the config).</summary>
    public void Retain(IReadOnlyCollection<string> liveKeys)
    {
        ArgumentNullException.ThrowIfNull(liveKeys);
        lock (gate)
        {
            var next = new Dictionary<string, Entry>(StringComparer.Ordinal);
            foreach (var (key, entry) in entries)
            {
                if (liveKeys.Contains(key))
                {
                    next[key] = entry;
                }
            }

            entries = next;
        }
    }

    /// <summary>Forgets everything: rcd is gone, and with it every remote.</summary>
    public void Clear()
    {
        lock (gate)
        {
            entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        }
    }

    private void Replace(string hostKey, Entry? entry)
    {
        // Copy on write: a reader never sees a half-changed table, and none holds the lock for long.
        var next = new Dictionary<string, Entry>(entries, StringComparer.Ordinal);
        if (entry is null)
        {
            next.Remove(hostKey);
        }
        else
        {
            next[hostKey] = entry;
        }

        entries = next;
    }
}
