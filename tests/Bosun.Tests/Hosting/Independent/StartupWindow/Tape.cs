namespace Bosun.Tests.Hosting.Independent.StartupWindow;

/// <summary>What happened, across every double, in one order.</summary>
internal enum Happened
{
    /// <summary>The test is about to raise a suspend. Bosun runs meanwhile and may not know of it yet.</summary>
    Suspend,

    /// <summary>Bosun has been told: from here on no mount may be sent (I8).</summary>
    SuspendSeen,
    Resume,
    ConfigPublished,
    RcdLaunched,
    RcdExited,
    Provision,
    ShallowProbe,
    DeepProbe,
    MountedProbe,
    MountSent,
    MountDone,
    Unmount,
}

/// <param name="Host">The host key, where the call has one.</param>
/// <param name="Drive">The drive, for the three mount entries.</param>
/// <param name="StartedAt">For a probe: the tape position when it was SENT. The entry itself is written
/// when it returns, so a probe that a suspend and resume overtook can be told from a fresh one.</param>
internal sealed record TapeEntry(int Index, Happened What, string? Host, string? Drive, bool Ok, int StartedAt)
{
    public override string ToString() =>
        $"{Index,4} {What} {Host} {Drive}{(Ok ? "" : " FAILED")}{(StartedAt != Index ? $" (sent at {StartedAt})" : "")}";
}

/// <summary>
/// One ordered log across the probe, rclone and the events the test raises. Separate call lists cannot
/// express the claims these tests make, which are all about order: no mount between a suspend and a
/// resume, no mount without a probe sent after the last wake.
/// </summary>
internal sealed class Tape
{
    private readonly object gate = new();
    private readonly List<TapeEntry> entries = [];

    public int Count
    {
        get
        {
            lock (gate)
            {
                return entries.Count;
            }
        }
    }

    public IReadOnlyList<TapeEntry> Entries
    {
        get
        {
            lock (gate)
            {
                return entries.ToList();
            }
        }
    }

    public int Record(Happened what, string? host = null, string? drive = null, bool ok = true, int? startedAt = null)
    {
        lock (gate)
        {
            var index = entries.Count;
            entries.Add(new TapeEntry(index, what, host, drive, ok, startedAt ?? index));
            return index;
        }
    }

    public IReadOnlyList<TapeEntry> Of(Happened what, string? host = null) =>
        Entries.Where(e => e.What == what && (host is null || e.Host == host)).ToList();

    public string Dump() => string.Join(Environment.NewLine, Entries);
}

/// <summary>One call held open until the test lets it go, or until its caller gives up on it. With
/// <paramref name="deaf"/> only the test ends it, and it then answers normally: a call that completes just as
/// its caller cancels it.</summary>
internal sealed class Hold(string point, bool deaf = false)
{
    private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Point { get; } = point;

    public Task Entered => entered.Task;

    public bool IsReleased => released.Task.IsCompleted;

    public void Release() => released.TrySetResult();

    internal Task PassAsync(CancellationToken cancellationToken)
    {
        entered.TrySetResult();
        return deaf ? released.Task : released.Task.WaitAsync(cancellationToken);
    }
}

/// <summary>
/// Named places in the doubles where a call can be held. Points: <c>list</c> (mount/listmounts, which
/// the supervisor's start calls before it looks at any host), <c>shallow:&lt;key&gt;</c>,
/// <c>deep:&lt;key&gt;</c> (the pre-mount probe), <c>mount:&lt;key&gt;</c> (a mount/mount that has been
/// sent), <c>unmount:&lt;drive&gt;</c> (a mount/unmount that has been sent) and <c>provision:&lt;key&gt;</c>. A hold catches the next call only.
/// </summary>
internal sealed class Checkpoints
{
    private readonly object gate = new();
    private readonly Dictionary<string, Hold> armed = new(StringComparer.Ordinal);
    private readonly List<Hold> all = [];

    public Hold Arm(string point) => Arm(point, deaf: false);

    /// <param name="point">Where to hold the next call.</param>
    /// <param name="deaf">See <see cref="Hold"/>.</param>
    public Hold Arm(string point, bool deaf)
    {
        lock (gate)
        {
            var hold = new Hold(point, deaf);
            armed[point] = hold;
            all.Add(hold);
            return hold;
        }
    }

    public void Disarm(Hold hold)
    {
        lock (gate)
        {
            if (armed.TryGetValue(hold.Point, out var current) && ReferenceEquals(current, hold))
            {
                armed.Remove(hold.Point);
            }
        }

        hold.Release();
    }

    /// <summary>The points at which something is being held right now.</summary>
    public IReadOnlyList<string> Holding()
    {
        lock (gate)
        {
            return [.. all.Where(h => h.Entered.IsCompleted && !h.IsReleased).Select(h => h.Point)];
        }
    }

    public void ReleaseAll()
    {
        lock (gate)
        {
            armed.Clear();
            foreach (var hold in all)
            {
                hold.Release();
            }
        }
    }

    public Task PassAsync(string point, CancellationToken cancellationToken)
    {
        Hold? hold;
        lock (gate)
        {
            armed.Remove(point, out hold);
        }

        return hold is null ? Task.CompletedTask : hold.PassAsync(cancellationToken);
    }
}
