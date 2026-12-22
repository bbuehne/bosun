namespace Bosun.Hosting;

/// <summary>
/// The ordered steps of leaving the application (bs-8wu8), each run even when an earlier one fails.
/// Extracted from <c>App.OnExit</c> so the rule is unit-testable without WPF.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists.</b> <c>OnExit</c> used to be a straight line of calls, and its first call (saving the
/// window's placement) could throw. Everything after it -- disposing the tray icon, stopping the host (which
/// unmounts), releasing the single-instance lock, completing the shutdown guard -- was then skipped. The Job
/// Object still killed rclone, so nothing hung, but the orderly unmount and the clean release were lost.
/// </para>
/// <para>
/// A step that throws is recorded through the supplied callback and the sequence carries on. The callback is
/// itself guarded: a logger that fails must not stop the steps after it either. Steps run in the order they
/// were added, on the calling thread, one at a time; a step that must wait (the host's stop) does so inside
/// itself.
/// </para>
/// </remarks>
public sealed class ExitSequence
{
    private readonly List<(string Name, Action Step)> _steps = [];
    private readonly Action<string, Exception> _recordFailure;

    /// <param name="recordFailure">Told the step's name and the exception when a step throws. Whatever it
    /// does with them, an exception from it is swallowed.</param>
    public ExitSequence(Action<string, Exception> recordFailure)
    {
        ArgumentNullException.ThrowIfNull(recordFailure);
        _recordFailure = recordFailure;
    }

    /// <summary>Appends a step. Returns this, so a sequence reads as a list.</summary>
    public ExitSequence Add(string name, Action step)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(step);
        _steps.Add((name, step));
        return this;
    }

    /// <summary>Runs every step in order and returns the names of the ones that threw (empty when all
    /// succeeded). Never throws.</summary>
    public IReadOnlyList<string> Run()
    {
        var failed = new List<string>();

        foreach (var (name, step) in _steps)
        {
            try
            {
                step();
            }
            catch (Exception ex)
            {
                failed.Add(name);
                try
                {
                    _recordFailure(name, ex);
                }
                catch
                {
                    // A broken log must not stop the steps that follow.
                }
            }
        }

        return failed;
    }
}
