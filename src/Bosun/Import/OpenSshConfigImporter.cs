using System.Globalization;
using System.IO;
using System.Text;
using Bosun.Configuration;

namespace Bosun.Import;

/// <summary>The concrete <c>Host</c> names found in <c>~/.ssh/config</c> and its includes.</summary>
public sealed record SshHostNameListing
{
    public IReadOnlyList<string> Names { get; init; } = [];

    public IReadOnlyList<string> Notices { get; init; } = [];

    public string? Failure { get; init; }

    /// <summary>True when <see cref="Failure"/> is that there is no config file.</summary>
    public bool NotFound { get; init; }

    public bool Succeeded => Failure is null;
}

/// <summary>
/// Imports from the user's OpenSSH client configuration (bs-coy8.1). Two steps, on purpose.
/// <see cref="ListHostNamesAsync"/> only <i>reads</i> the config for the concrete <c>Host</c> names (it
/// skips patterns with <c>*</c> or <c>?</c> and negations with <c>!</c>, and follows <c>Include</c>).
/// <see cref="ResolveAsync"/> then asks ssh itself, with <c>ssh -G</c>, what that one name means, so the
/// precedence, <c>Match</c> and <c>Host</c> pattern rules are ssh's, not a copy of them here.
/// </summary>
/// <remarks>
/// <b>Resolve only the name the user picked.</b> <c>ssh -G</c> evaluates <c>Match</c> blocks as a real
/// connection does, and <c>Match exec</c> runs its command to decide whether it matches (by inference
/// from ssh(1) and ssh_config(5); the OpenSSH source evaluates the config before it prints). Resolving
/// every listed name would run those commands once per name, unasked.
///
/// <para>Facts checked against OpenSSH portable's <c>ssh.c</c> and <c>readconf.c</c>: <c>-G</c> prints
/// lower-case keys (<c>hostname</c>, <c>port</c>, <c>user</c>, <c>identityfile</c> once per file,
/// <c>proxyjump</c> or <c>proxycommand</c> only when set); <c>--</c> ends the option list; the
/// destination argument is split at '@' and read as a URI when it starts with <c>ssh://</c>, so such a
/// name is refused here; with no <c>IdentityFile</c> configured it prints the default key paths
/// (<c>~/.ssh/id_rsa</c>, <c>id_ed25519</c>, ...) whether or not they exist, so a key inside
/// <c>~/.ssh</c> is offered only when the file is there. <c>user</c> is the local account name when
/// the config sets none, which is what ssh would send.</para>
///
/// <para>Whatever <c>Include</c> relative paths mean to ssh_config(5): files without an absolute path
/// are looked for in <c>~/.ssh</c> for a user config. A glob is expanded in the last path segment only
/// and in lexical order; a wildcard in a folder name is not followed (a notice says so).</para>
/// </remarks>
public sealed class OpenSshConfigImporter(
    IImportFiles files, ISshConfigDumper dumper, string userProfileDirectory)
{
    public const int MaxFileBytes = 1024 * 1024;
    public const int MaxNames = 5000;
    private const int MaxIncludeDepth = 16; // ssh's own MAX_INCLUDE_DEPTH
    private const int MaxFilesRead = 200;
    private const int MaxDumpLines = 5000;
    private const int MaxNameLength = 255;

    private readonly string _sshDirectory = Path.Combine(userProfileDirectory, ".ssh");

    public async Task<SshHostNameListing> ListHostNamesAsync(CancellationToken cancellationToken)
    {
        var state = new ListState();
        var top = Path.Combine(_sshDirectory, "config");
        var read = await files.ReadTextAsync(top, MaxFileBytes, cancellationToken).ConfigureAwait(false);
        switch (read.Status)
        {
            case ImportFileStatus.NotFound:
                return new SshHostNameListing { Failure = "There is no ssh config file (~/.ssh/config).", NotFound = true };
            case ImportFileStatus.TooLarge:
                return new SshHostNameListing { Failure = "The ssh config file is larger than 1 MB, so it was not read." };
            case ImportFileStatus.Unreadable:
                return new SshHostNameListing { Failure = "The ssh config file could not be read." };
        }

        state.FilesRead = 1;
        state.Stack.Add(Normalize(top));
        await ReadConfigAsync(read.Text!, depth: 1, state, cancellationToken).ConfigureAwait(false);

        if (state.Names.Count == 0)
        {
            state.Notices.Add("The ssh config has no Host entries with a plain name.");
        }

        return new SshHostNameListing { Names = state.Names, Notices = state.Notices };
    }

    /// <summary>Asks ssh what <paramref name="hostName"/> means and returns it as a connection. Never
    /// throws for a name or an ssh failure: those are an unusable result with the reason.</summary>
    public async Task<ImportedConnection> ResolveAsync(string hostName, CancellationToken cancellationToken)
    {
        var problem = CheckName(hostName);
        if (problem is not null)
        {
            return ImportedConnectionFactory.Unusable(ImportSource.OpenSshConfig, hostName, problem);
        }

        SshDumpResult dump;
        try
        {
            dump = await dumper.DumpAsync(hostName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ImportedConnectionFactory.Unusable(
                ImportSource.OpenSshConfig, hostName, "ssh could not be run (" + ex.GetType().Name + ").");
        }

        if (!dump.Succeeded)
        {
            return ImportedConnectionFactory.Unusable(
                ImportSource.OpenSshConfig, hostName, "ssh could not describe it: " + dump.Failure);
        }

        string? hostname = null;
        string? user = null;
        string? portText = null;
        string? proxyJump = null;
        string? proxyCommand = null;
        var identityFiles = new List<string>();
        var lineCount = 0;
        foreach (var rawLine in dump.Output.Split('\n'))
        {
            if (++lineCount > MaxDumpLines)
            {
                break;
            }

            var line = rawLine.Trim();
            var space = line.IndexOf(' ');
            if (space <= 0)
            {
                continue;
            }

            var key = line[..space];
            var value = line[(space + 1)..].Trim();
            switch (key)
            {
                case "hostname": hostname ??= value; break;
                case "user": user ??= value; break;
                case "port": portText ??= value; break;
                case "identityfile": identityFiles.Add(value); break;
                case "proxyjump": proxyJump ??= value; break;
                case "proxycommand": proxyCommand ??= value; break;
            }
        }

        var notices = new List<string>();
        if (IsProxy(proxyJump) || IsProxy(proxyCommand))
        {
            notices.Add(
                "The ssh config sends this host through a ProxyJump or ProxyCommand. Bosun's drive mounts do not read the " +
                "ssh config, so the mount would not go through the jump host.");
        }

        var port = 22;
        if (portText is not null && !int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port))
        {
            return ImportedConnectionFactory.Unusable(ImportSource.OpenSshConfig, hostName, "ssh reports a port that is not a number.");
        }

        var keyFile = PickKeyFile(identityFiles);
        if (keyFile is null)
        {
            notices.Add("No key file was found for it (none is set, and no default key exists in ~/.ssh); choose one in the form.");
        }

        return ImportedConnectionFactory.Create(
            ImportSource.OpenSshConfig, hostName, hostname, port, user, keyFile, remoteFolder: null, notices);
    }

    // What ssh would read as an option or a URL, and what could not be one Host name, is refused.
    internal static string? CheckName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength)
        {
            return "Its name is empty or too long.";
        }

        if (name[0] == '-'
            || name.Contains('@')
            || name.StartsWith("ssh:", StringComparison.OrdinalIgnoreCase)
            || name.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '"' or '\'' or '*' or '?' or '!'))
        {
            return "Its name cannot be passed to ssh safely (it starts with '-', or has '@', a space, a quote or a wildcard).";
        }

        return null;
    }

    private static bool IsProxy(string? value) =>
        !string.IsNullOrWhiteSpace(value) && !string.Equals(value.Trim(), "none", StringComparison.OrdinalIgnoreCase);

    // The first listed key that can be offered. A key inside ~/.ssh must exist (ssh prints the default
    // names whether or not they do); a key elsewhere is named in the config on purpose and is offered
    // as written -- not looked for, since a path on a mounted or network drive can block. The form's
    // save checks it, the way it checks every identity file. A network or device path is never offered.
    private string? PickKeyFile(List<string> candidates)
    {
        var sshPrefix = Normalize(_sshDirectory).TrimEnd('\\') + "\\";
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate) || string.Equals(candidate, "none", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var path = Normalize(ExpandHome(candidate));
            if (!Path.IsPathRooted(path)
                || ConfigValidator.IsUncOrDevicePath(path)
                || ConfigValidator.HasUnsafeIdentityFileCharacters(path))
            {
                continue;
            }

            if (path.StartsWith(sshPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (files.FileExists(path))
                {
                    return path;
                }

                continue;
            }

            return path;
        }

        return null;
    }

    private string ExpandHome(string path)
    {
        if (path == "~")
        {
            return userProfileDirectory;
        }

        return path.Length > 1 && path[0] == '~' && path[1] is '/' or '\\'
            ? Path.Combine(userProfileDirectory, path[2..])
            : path;
    }

    private static string Normalize(string path) => path.Replace('/', '\\');

    private sealed class ListState
    {
        public List<string> Names { get; } = [];

        public HashSet<string> Seen { get; } = new(StringComparer.Ordinal);

        public List<string> Notices { get; } = [];

        public HashSet<string> Stack { get; } = new(StringComparer.OrdinalIgnoreCase);

        public int FilesRead { get; set; }
    }

    private async Task ReadConfigAsync(string text, int depth, ListState state, CancellationToken cancellationToken)
    {
        foreach (var rawLine in text.Split('\n'))
        {
            if (state.Names.Count >= MaxNames)
            {
                AddOnce(state, $"Only the first {MaxNames} host names were read.");
                return;
            }

            var parsed = ParseLine(rawLine);
            if (parsed is null)
            {
                continue;
            }

            var (keyword, args) = parsed.Value;
            if (keyword.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var arg in args)
                {
                    if (arg.Length > 0 && arg[0] != '!' && arg.IndexOfAny(['*', '?']) < 0 && state.Seen.Add(arg))
                    {
                        state.Names.Add(arg);
                    }
                }
            }
            else if (keyword.Equals("Include", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var pattern in args)
                {
                    await IncludeAsync(pattern, depth, state, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task IncludeAsync(string pattern, int depth, ListState state, CancellationToken cancellationToken)
    {
        if (depth >= MaxIncludeDepth)
        {
            AddOnce(state, "Some Include lines were not followed: they are nested too deeply.");
            return;
        }

        if (pattern.Contains('$') || pattern.Contains('%'))
        {
            AddOnce(state, "An Include line with an environment variable or token was not followed.");
            return;
        }

        var expanded = ExpandHome(pattern);
        var full = Normalize(Path.IsPathRooted(expanded) ? expanded : Path.Combine(_sshDirectory, expanded));
        var directory = Path.GetDirectoryName(full);
        var filePattern = Path.GetFileName(full);
        if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(filePattern)
            || ConfigValidator.IsUncOrDevicePath(directory))
        {
            AddOnce(state, "An Include line that could not be followed was skipped.");
            return;
        }

        if (directory.IndexOfAny(['*', '?', '[']) >= 0)
        {
            AddOnce(state, "An Include line with a wildcard in a folder name was not followed.");
            return;
        }

        IEnumerable<string> targets;
        if (filePattern.IndexOfAny(['*', '?']) >= 0)
        {
            targets = files.ListFileNames(directory)
                .Where(name => WildcardMatches(filePattern, name))
                .OrderBy(name => name, StringComparer.Ordinal)
                .Select(name => Path.Combine(directory, name));
        }
        else
        {
            targets = [full];
        }

        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = Normalize(target);
            if (state.Stack.Contains(key))
            {
                continue; // an include cycle: ssh would stop it too
            }

            if (state.FilesRead >= MaxFilesRead)
            {
                AddOnce(state, $"Only the first {MaxFilesRead} config files were read.");
                return;
            }

            var read = await files.ReadTextAsync(target, MaxFileBytes, cancellationToken).ConfigureAwait(false);
            if (read.Status == ImportFileStatus.TooLarge)
            {
                AddOnce(state, "An included file larger than 1 MB was skipped.");
                continue;
            }

            if (read.Status != ImportFileStatus.Read)
            {
                continue; // ssh ignores an Include that matches nothing
            }

            state.FilesRead++;
            state.Stack.Add(key);
            try
            {
                await ReadConfigAsync(read.Text!, depth + 1, state, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                state.Stack.Remove(key);
            }
        }
    }

    private static void AddOnce(ListState state, string notice)
    {
        if (!state.Notices.Contains(notice))
        {
            state.Notices.Add(notice);
        }
    }

    // '*' and '?' only, as in a file name glob; a name starting with '.' needs a pattern that does too.
    internal static bool WildcardMatches(string pattern, string name)
    {
        if (name.StartsWith('.') && !pattern.StartsWith('.'))
        {
            return false;
        }

        int p = 0, n = 0, star = -1, mark = 0;
        while (n < name.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(name[n])) && pattern[p] != '*')
            {
                p++;
                n++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = n;
            }
            else if (star >= 0)
            {
                p = star + 1;
                n = ++mark;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;
    }

    // One config line as keyword plus arguments: the keyword ends at white space or '='; arguments are
    // white-space separated, may be "quoted", and a '#' that starts an argument begins a comment.
    internal static (string Keyword, List<string> Args)? ParseLine(string line)
    {
        var i = 0;
        while (i < line.Length && char.IsWhiteSpace(line[i]))
        {
            i++;
        }

        if (i >= line.Length || line[i] == '#')
        {
            return null;
        }

        var start = i;
        while (i < line.Length && !char.IsWhiteSpace(line[i]) && line[i] != '=')
        {
            i++;
        }

        var keyword = line[start..i];
        while (i < line.Length && char.IsWhiteSpace(line[i]))
        {
            i++;
        }

        if (i < line.Length && line[i] == '=')
        {
            i++;
        }

        var args = new List<string>();
        var token = new StringBuilder();
        while (i < line.Length)
        {
            while (i < line.Length && char.IsWhiteSpace(line[i]))
            {
                i++;
            }

            if (i >= line.Length || line[i] == '#')
            {
                break;
            }

            token.Clear();
            var quoted = false;
            while (i < line.Length && (quoted || !char.IsWhiteSpace(line[i])))
            {
                if (line[i] == '"')
                {
                    quoted = !quoted;
                }
                else
                {
                    token.Append(line[i]);
                }

                i++;
            }

            args.Add(token.ToString());
        }

        return (keyword, args);
    }
}
