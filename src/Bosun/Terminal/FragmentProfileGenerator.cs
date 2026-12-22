using System.Globalization;
using Bosun.Configuration;

namespace Bosun.Terminal;

/// <summary>
/// Maps configured hosts to Terminal profiles (E7b, bs-i0q). Pure function from config to model --
/// no filesystem, no process, no <see cref="IHostConfigStore"/> dependency.
/// </summary>
/// <remarks>
/// <para>
/// <b>The commandline (ADR-013 as amended by bs-dkm).</b> Connects using the host's own
/// <see cref="HostConfig.Hostname"/>, <see cref="HostConfig.Port"/>, <see cref="HostConfig.User"/>
/// and <see cref="HostConfig.IdentityFile"/> -- the four fields the Add Host dialog collects for
/// exactly this purpose. <see cref="HostConfig.Key"/> remains Bosun's stable identity (it is still
/// the GUID hash input, Decision 2) but is no longer an ssh target; see
/// <see cref="BuildSshInvocation"/> for why that changed.
/// </para>
/// <para>
/// <b>Hosts with <c>mount.mode = "none"</c> still get a profile.</b> Terminal-profile generation
/// reads only <see cref="HostConfig.Key"/>/<see cref="HostConfig.DisplayName"/>/
/// <see cref="HostConfig.Session"/> -- never <see cref="HostConfig.Mount"/> -- so a mount-less jump
/// host is included automatically, with no special-casing needed (ADR-008: the terminal and mount
/// axes are independent).
/// </para>
/// <para>
/// <b>The inner ssh invocation vs. the outer Terminal commandline.</b>
/// <see cref="BuildSshInvocation"/> returns exactly one of E8's two recognised forms
/// (<see cref="SessionMonitor.SshCommandLineParser"/>) regardless of
/// <see cref="SessionConfig.Reconnect"/>. When reconnect is off, that string IS the profile's
/// <c>commandline</c> field verbatim. When reconnect is on, the profile's <c>commandline</c> is a
/// <c>cmd.exe</c> loop that WRAPS this string as the literal child command it repeatedly launches
/// -- see <see cref="CreateProfile"/>'s remarks for why that distinction matters to E8.
/// </para>
/// </remarks>
public static class FragmentProfileGenerator
{
    /// <summary>The fragment "app-name" -- the directory name under
    /// <c>...\Windows Terminal\Fragments\</c> (<c>Fragments\Bosun\bosun.json</c>) and the first hop
    /// of <see cref="TerminalGuid.DeriveProfileGuid"/>.</summary>
    public const string AppName = "Bosun";

    /// <summary>Every profile sets this explicitly (see <see cref="FragmentProfile.StartingDirectory"/>'s
    /// remarks on why relying on Terminal's undocumented default is not safe). There is no
    /// per-host config field for it -- <c>%USERPROFILE%</c> is a fixed, sane default for every
    /// profile Bosun emits.</summary>
    public const string DefaultStartingDirectory = "%USERPROFILE%";

    /// <summary>Fallback tmux session name used only if <see cref="SessionConfig.Tmux"/> is true but
    /// <see cref="SessionConfig.TmuxSession"/> is null/empty. <c>ConfigValidator</c>'s
    /// <c>tmux-requires-session</c> rule (bs-ze7) should have caught this before it ever reaches
    /// here -- this fallback is defence-in-depth only, matching the same pattern already used for
    /// <c>failures_before_unmount</c> and <c>vfs_cache_mode</c>: validation is the real guard, this
    /// is what keeps the generator from throwing or producing a malformed commandline if it is ever
    /// bypassed (e.g. a config loaded before the rule existed).</summary>
    public const string DefaultTmuxSession = "main";

    /// <summary>
    /// How many attempts in a row may fail quickly before <see cref="WrapWithReconnectLoop"/> gives up
    /// (bs-ew1, reshaped by bs-ghrz). An attempt "fails quickly" when ssh exits with 255 after running
    /// for less than <see cref="ReconnectStableSeconds"/>; a connection that lasted longer than that
    /// starts the count again, so a tab that survives several separate drops is never ended by the
    /// total. The cap exists to stop endless retries when something is wrong that waiting does not fix
    /// (a host that is down, a refused key). A missing <c>ssh.exe</c> does not need the cap: that is
    /// recognised by its own exit code and stops at once.
    /// </summary>
    public const int MaxReconnectAttempts = 5;

    /// <summary>The pause before the first reconnect, in seconds (bs-ghrz). It doubles for each
    /// further quick failure: 5, 10, 20 and 40 seconds between the five attempts, about 75 seconds
    /// in all, long enough for a network to come back after a drop or a resume.</summary>
    public const int ReconnectFirstPauseSeconds = 5;

    /// <summary>A connection that ran at least this long, in seconds, counts as having worked: the
    /// failure count and the pause start again from the beginning (bs-ghrz).</summary>
    public const int ReconnectStableSeconds = 60;

    /// <summary>The exit code <c>cmd.exe</c> gives for "command not found" (here <c>ssh</c> is not on
    /// PATH). It is at least 255, so the first form of the loop retried it like a dropped connection.</summary>
    private const int CmdCommandNotFoundExitCode = 9009;

    /// <summary>
    /// Builds the whole fragment document -- one profile per host in <paramref name="hosts"/>,
    /// ordered by display name for a stable, diff-friendly output (Terminal itself does not care
    /// about array order, but a stable order keeps repeated writes from producing unnecessary
    /// churn / noisy git diffs of hand-inspected fragments during development).
    /// </summary>
    public static FragmentDocument CreateDocument(IEnumerable<HostConfig> hosts) => new()
    {
        Profiles = hosts
            .Select(CreateProfile)
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToArray(),
    };

    /// <summary>
    /// Builds a single host's profile.
    /// </summary>
    /// <remarks>
    /// The GUID hash input is <see cref="HostConfig.Key"/>, not <see cref="HostConfig.DisplayName"/>
    /// (ADR-013 Decision 2): the config key is Bosun's stable identity everywhere else in the
    /// system, so renaming <c>display_name</c> must not orphan the user's per-profile Terminal
    /// customisation the way it would if Terminal derived the GUID itself from the profile's
    /// <c>name</c> field.
    /// </remarks>
    public static FragmentProfile CreateProfile(HostConfig host)
    {
        ArgumentNullException.ThrowIfNull(host);

        var sshInvocation = BuildSshInvocation(host);
        var commandLine = host.Session.Reconnect ? WrapWithReconnectLoop(sshInvocation) : sshInvocation;

        return new FragmentProfile
        {
            Name = host.DisplayName,
            Guid = TerminalGuid.DeriveProfileGuid(AppName, host.Key),
            CommandLine = commandLine,
            StartingDirectory = DefaultStartingDirectory,
            // Absent colours mean Terminal's own default (bs-aoq): null here, and the serialiser
            // drops a null, so the key is omitted rather than written as an empty string.
            ColorScheme = string.IsNullOrWhiteSpace(host.Session.ColorScheme) ? null : host.Session.ColorScheme,
            TabColor = string.IsNullOrWhiteSpace(host.Session.TabColor) ? null : host.Session.TabColor,
        };
    }

    /// <summary>
    /// The exact command that ends up as <c>ssh.exe</c>'s own argv, whether or not
    /// <see cref="SessionConfig.Reconnect"/> wraps it:
    /// <code>
    /// ssh -i "&lt;identity_file&gt;" -p &lt;port&gt; -- &lt;user&gt;@&lt;hostname&gt;
    /// ssh -t -i "&lt;identity_file&gt;" -p &lt;port&gt; -- &lt;user&gt;@&lt;hostname&gt; tmux new -A -s &lt;session&gt;
    /// </code>
    /// Exposed separately from <see cref="CreateProfile"/> so callers -- including the E7/E8
    /// contract test -- can verify what <c>ssh.exe</c> itself will be launched with, independent of
    /// whatever process launches it (Terminal directly, or <c>cmd.exe</c> via the reconnect loop).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why the fully-specified form (ADR-013 Amendment 1, bs-dkm).</b> This used to emit
    /// <c>ssh &lt;config-key&gt;</c>, on the reasoning that a bare alias lets the user's own
    /// <c>ssh_config</c> stay in charge of <c>ProxyJump</c> and friends. The cost was a
    /// prerequisite: a matching <c>Host &lt;config-key&gt;</c> block had to exist, or ssh falls
    /// back to treating the alias as a literal hostname and DNS fails. Documenting that
    /// prerequisite did not stop it being hit -- a host added through the GUI, with hostname,
    /// port, user and key all filled in, mounted its drive and then could not open a terminal.
    /// Collecting exactly the four fields needed to connect and then not using them is the wrong
    /// trade for a tool whose hosts are created in a dialog.
    /// </para>
    /// <para>
    /// <c>ssh_config</c> is not cut out of the picture by this. ssh matches <c>Host</c> patterns
    /// against the target given on the command line, so a <c>Host &lt;hostname&gt;</c> block still
    /// applies, and <c>ProxyJump</c> keyed on the real hostname still works -- it simply no longer
    /// *requires* an invented per-host alias to exist first. Explicit command-line options
    /// override the config file, which is the precedence a user filling in the dialog expects.
    /// </para>
    /// <para>
    /// <b>Quoting.</b> The identity path is quoted because key paths can contain spaces, and an
    /// unquoted one would split into two argv entries. Verified against a real <c>cmd.exe</c> that
    /// this survives the reconnect wrapper intact -- the nested quotes inside
    /// <c>cmd.exe /c "..."</c> do not need <c>/s</c>, and a real <c>ssh -G</c> through the wrapper
    /// resolves identityfile, port, user and hostname correctly. A leading <c>~</c> is passed
    /// through unexpanded on purpose: Windows OpenSSH expands it itself (also verified), so
    /// expanding it here would buy nothing and would cost this method its purity.
    /// </para>
    /// <para>
    /// <b>Untrusted-looking values (bs-6fj).</b> Every host value here is interpolated verbatim --
    /// nothing is escaped, because <c>ConfigValidator</c> rejects any value outside an allow-list
    /// at load (rules <c>invalid-hostname</c>, <c>invalid-user</c>, <c>invalid-port</c>,
    /// <c>invalid-tmux-session</c>, <c>invalid-identity-file-characters</c>). That is what keeps
    /// <c>&amp; | " % ! )</c>, whitespace and newlines out of the <c>cmd.exe</c> loop. The
    /// <c>--</c> before the destination is the second layer: even a value that somehow bypassed
    /// validation and started with <c>-</c> would be read by ssh as the destination, not as an
    /// option such as <c>-oProxyCommand=...</c>. The first layer is the real guard; this method
    /// does not defend against other characters.
    /// </para>
    /// </remarks>
    public static string BuildSshInvocation(HostConfig host)
    {
        ArgumentNullException.ThrowIfNull(host);

        // -t is required for tmux (allocate a TTY for a remote command) and must precede the
        // target, like every other option.
        var command = host.Session.Tmux ? "ssh -t" : "ssh";

        // IdentityFile is `required` and validated to exist (I10), but an empty string is still
        // representable -- and emitting a bare `-i ` would make ssh swallow the following token
        // as its value, silently targeting the wrong thing.
        if (!string.IsNullOrWhiteSpace(host.IdentityFile))
        {
            command += $" -i \"{host.IdentityFile}\"";
        }

        // "--" ends option parsing, so the destination can never be read as an option (bs-6fj).
        // It comes after every option and immediately before user@hostname; the remote command
        // that follows the destination is unaffected.
        command += $" -p {host.Port.ToString(CultureInfo.InvariantCulture)} -- {host.User}@{host.Hostname}";

        if (!host.Session.Tmux)
        {
            return command;
        }

        var session = string.IsNullOrWhiteSpace(host.Session.TmuxSession) ? DefaultTmuxSession : host.Session.TmuxSession;
        return $"{command} tmux new -A -s {session}";
    }

    /// <summary>
    /// Wraps <paramref name="sshInvocation"/> in a <c>cmd.exe</c> loop that reconnects when the
    /// connection drops (exit code 255), waits longer before each further quick failure, and stops
    /// on anything else -- docs/CONFIG-SCHEMA.md's <c>session.reconnect</c> row.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>What the loop does (bs-ghrz).</b> After each run of ssh it reads the exit code and the
    /// clock. Exit 0 or any code other than 255 ends the loop with that code (the user typed
    /// <c>exit</c>, or ssh refused something reconnecting cannot fix). Exit 9009 -- <c>cmd.exe</c>'s
    /// "command not found" -- prints that <c>ssh.exe</c> was not found and stops at once. Exit 255 is
    /// a dropped connection: if the run lasted <see cref="ReconnectStableSeconds"/> or longer the
    /// failure count and the pause start again, then the count goes up by one; at
    /// <see cref="MaxReconnectAttempts"/> quick failures in a row the loop gives up with the last exit
    /// code; otherwise it prints a one-line notice and pauses for <see cref="ReconnectFirstPauseSeconds"/>
    /// seconds, doubling each time, before the next attempt.
    /// </para>
    /// <para>
    /// <b>The pause is <c>ping -n N+1 127.0.0.1</c>, not <c>timeout</c>.</b> <c>timeout.exe</c> reads the
    /// console's input and fails at once ("Input redirection is not supported") when stdin is not a
    /// console, which would turn the pause into no pause. <c>ping</c> against loopback needs no
    /// input, sends one echo per second, and Ctrl+C ends it (checked in a real console, see the
    /// bs-ghrz notes), so the wait stays interruptible. Ctrl+C reaches the loop only while ssh is not
    /// running: ssh puts the console in raw mode and sends Ctrl+C to the remote side.
    /// </para>
    /// <para>
    /// <b>How "lasted long enough" is measured.</b> <c>cmd.exe</c> has no clock but <c>%TIME%</c>, so the
    /// loop reads it (with <c>!TIME!</c>, because <c>%TIME%</c> would be expanded once, before the loop
    /// runs) before and after ssh and converts both to seconds since midnight. Limits, all harmless:
    /// a run that crosses midnight is corrected by adding a day, a run longer than 24 hours reads as
    /// shorter (it then counts as one quick failure, nothing worse), and a clock change during a run
    /// skews that one measurement. A blank-padded hour (<c> 9:05</c>) is padded with a zero first, and
    /// the digits are read with a leading 1 so that 08 and 09 are not taken as octal. The field
    /// positions (HH:MM:SS) are the same in every Windows locale; only the separators differ, and the
    /// loop does not read them.
    /// </para>
    /// <para>
    /// <b>Why this doesn't change what E8 sees.</b> Terminal's <c>commandline</c> field launches a
    /// process directly (no shell interprets it) -- so a retry loop needs an actual shell to host
    /// it, which is why the OUTER process here is <c>cmd.exe</c>, not <c>ssh.exe</c>. But the INNER
    /// command the loop repeatedly launches is <paramref name="sshInvocation"/> verbatim, so the
    /// <c>ssh.exe</c> CHILD process <c>cmd.exe</c> spawns each iteration has exactly the same
    /// command line E8's <see cref="SessionMonitor.SshCommandLineParser"/> already recognises --
    /// <see cref="SessionMonitor.SshCommandLineParser"/> reads a live <c>ssh.exe</c> process's own
    /// argv via CIM, not Terminal's top-level <c>commandline</c> field, so it never sees the
    /// <c>cmd.exe</c> wrapper at all. What it WOULD break is feeding the full wrapped string (this
    /// method's return value) into the parser directly, as one might naively do for a "does E7's
    /// output round-trip through E8" test -- that returns null, correctly, because the wrapped
    /// string's own first token is <c>cmd.exe</c>, not <c>ssh</c>. The contract test in
    /// <c>tests/Bosun.Tests/Terminal</c> therefore feeds <see cref="BuildSshInvocation"/>'s result,
    /// not this method's, into the parser.
    /// </para>
    /// <para>
    /// <b>Why exit 255 is compared with "neq", not "errorlevel 255" (bs-ew1, bs-ghrz).</b> <c>if errorlevel
    /// 255</c> is "greater than or equal to 255", so it also matches 9009 and would retry a missing
    /// <c>ssh.exe</c> forever (verified against a real <c>cmd.exe</c>). The loop copies the code into
    /// a variable straight after ssh returns and compares it for equality with 255 and with 9009.
    /// </para>
    /// <para>
    /// <b>Three non-obvious <c>cmd.exe</c> quirks this depends on, verified against a real
    /// <c>cmd.exe</c> in a throwaway script (never committed, never touching this repo).</b>
    /// (1) When this whole string is launched via <c>cmd.exe /d /c "..."</c> -- a single command
    /// line, not a <c>.bat</c> file -- plain <c>%errorlevel%</c> substitution happens ONCE, at parse
    /// time, for the entire line, before anything in it has run; it is therefore always stale (here,
    /// always 0). Delayed expansion (<c>/v:on</c>, and <c>!errorlevel!</c> instead of
    /// <c>%errorlevel%</c>) is required to read the real, current value. (2) An un-parenthesized
    /// <c>if condition action</c> followed by <c>&amp; nextStatement</c>, in this same single-line
    /// context, does NOT let <c>nextStatement</c> run unconditionally the way it would inside a
    /// <c>.bat</c> file -- when the condition is false, the <c>&amp;</c>-chained statement after it is
    /// swallowed along with the untaken branch. Every <c>if</c> below is therefore wrapped in its own
    /// outer parens so it cannot absorb what follows it. (3) <c>set /a</c> prints its result when it
    /// is not inside a batch file, so every <c>set /a</c> carries a <c>&gt;nul</c> in front of it (in
    /// front, because a digit directly before <c>&gt;</c> would be read as a file handle).
    /// </para>
    /// <para>
    /// The text of every message avoids <c>( ) &amp; | &lt; &gt; ^ % !</c>, which <c>cmd.exe</c> would
    /// read inside the loop.
    /// </para>
    /// </remarks>
    internal static string WrapWithReconnectLoop(string sshInvocation) =>
        "cmd.exe /d /q /v:on /c \"" +
        $"set f=0& set w={ReconnectFirstPauseSeconds}& " +
        "for /l %n in (1,0,2) do (" +
        // Start time, then ssh, then its exit code and the end time, with nothing in between that could change them.
        "set t0=!time: =0!& " + sshInvocation + " & set rc=!errorlevel!& set t1=!time: =0!& " +
        $"(if !rc!=={CmdCommandNotFoundExitCode} (echo Bosun: ssh.exe was not found -- install the Windows OpenSSH client or add it to PATH & exit /b {CmdCommandNotFoundExitCode})) & " +
        "(if !rc! neq 255 (exit /b !rc!)) & " +
        // Seconds ssh ran, via seconds since midnight; +1 day if the clock wrapped.
        ">nul set /a \"e=(1!t1:~0,2!-100)*3600+(1!t1:~3,2!-100)*60+(1!t1:~6,2!-100), " +
        "b=(1!t0:~0,2!-100)*3600+(1!t0:~3,2!-100)*60+(1!t0:~6,2!-100), d=e-b\" & " +
        "(if !d! lss 0 (>nul set /a d+=86400)) & " +
        // A connection that lasted starts the count and the pause again.
        $"(if !d! geq {ReconnectStableSeconds} (set f=0& set w={ReconnectFirstPauseSeconds})) & " +
        ">nul set /a f+=1 & " +
        $"(if !f! geq {MaxReconnectAttempts} (echo Bosun: giving up after {MaxReconnectAttempts} failed attempts in a row -- last exit code !rc! & exit /b !rc!)) & " +
        "echo Bosun: connection lost -- reconnecting in !w! s -- Ctrl+C to stop & " +
        ">nul set /a pn=w+1 & " +
        "ping -n !pn! 127.0.0.1 >nul & " +
        ">nul set /a w*=2" +
        ")\"";
}
