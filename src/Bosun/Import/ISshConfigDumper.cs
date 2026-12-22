namespace Bosun.Import;

/// <summary>The outcome of <c>ssh -G</c>: its standard output, or why it could not run.</summary>
public readonly record struct SshDumpResult(bool Succeeded, string Output, string? Failure)
{
    public static SshDumpResult Ok(string output) => new(true, output, null);

    public static SshDumpResult Failed(string failure) => new(false, string.Empty, failure);
}

/// <summary>
/// Runs <c>ssh -G -- &lt;host&gt;</c> and returns what it printed (bs-coy8.1): ssh's own answer to "what
/// would you connect to for this name", so Bosun does not reimplement ssh_config's matching rules. A
/// seam so no default-suite test starts a process.
/// </summary>
/// <remarks>
/// <b>Evaluating <c>Match</c> blocks can run commands.</b> <c>ssh -G</c> evaluates <c>Host</c> and
/// <c>Match</c> blocks exactly as a connection would, and a <c>Match exec</c> block runs its command to
/// decide whether it applies. So the importer resolves only the one name the user picked, never the
/// whole list.
/// </remarks>
public interface ISshConfigDumper
{
    /// <summary>The caller has already rejected names ssh would read as an option or a URL. An
    /// implementation must pass the name as one argument (no shell), start no window, bound the run
    /// with a timeout and cap the output it keeps.</summary>
    Task<SshDumpResult> DumpAsync(string hostName, CancellationToken cancellationToken);
}
