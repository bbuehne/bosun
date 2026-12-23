using System.Text;

namespace Bosun.Diagnostics;

/// <summary>
/// The "what is in this zip about you" section of <c>summary.txt</c> (bs-idzn). It is written for the
/// person deciding whether to attach the bundle to a public issue, so it says in plain words which
/// personal details REMAIN as well as what was removed.
/// </summary>
/// <remarks>
/// <para>
/// The text is a table, not prose, so a test can hold it to the code: for every <see cref="Kept"/> entry,
/// <c>DiagnosticsBundlePrivacyTests</c> plants a marker where the entry says it is kept and finds it in
/// every file listed; for every <see cref="Removed"/> entry it plants a secret of that shape everywhere
/// and finds it in none; and every file a bundle writes is named by some <see cref="Kept"/> entry. Add a
/// collector and the last check fails until the notice says what it brings in.
/// </para>
/// <para>
/// The wording is also run through the redactor with the rest of <c>summary.txt</c>, so it must not
/// contain text that looks like a secret (a word such as password followed by a colon or an equals
/// sign). The same test checks that.
/// </para>
/// </remarks>
internal static class DiagnosticsPrivacyNotice
{
    /// <param name="Id">A stable name the tests key their planted values by.</param>
    /// <param name="What">The sentence the reader sees.</param>
    /// <param name="Files">The zip entries it appears in. A name ending in <c>/</c> is a folder.</param>
    internal sealed record Detail(string Id, string What, IReadOnlyList<string> Files);

    /// <summary>Personal details that are in the bundle on purpose.</summary>
    internal static readonly IReadOnlyList<Detail> Kept =
    [
        new("host-key",
            "The short name you gave each host in hosts.toml (the part after \"hosts.\", for example example-nas).",
            ["config.redacted.toml", "hosts.json", "summary.txt", "rclone-mounts.json", "logs/"]),
        new("host-address",
            "The host names or network addresses of your SSH hosts (the hostname setting).",
            ["config.redacted.toml", "logs/"]),
        new("user-names",
            "The user names you log in with on those hosts (the user setting).",
            ["config.redacted.toml", "logs/"]),
        new("key-paths",
            "The folder paths of your SSH key files (the identity_file setting). The key files themselves are never opened or copied.",
            ["config.redacted.toml", "logs/"]),
        new("remote-folders",
            "The folders you mount on each host (the remote_path setting).",
            ["config.redacted.toml", "rclone-mounts.json", "summary.txt", "logs/"]),
        new("drive-letters",
            "Every drive letter on this PC and its type (fixed disk, network and so on), including drives that are not Bosun's.",
            ["drives.json", "summary.txt"]),
        new("remote-sessions",
            "If you use remote sessions: your tunnel address (tunnel_hostname), Cloudflare team domain (access_team_domain), application audience tag (access_audience), email address (allowed_email) and development folder (development_area). The client id of a service token is removed, because its setting name contains the word token.",
            ["config.redacted.toml"]),
        new("comments",
            "Any notes or comments you typed into hosts.toml.",
            ["config.redacted.toml"]),
        new("windows-user",
            "Your Windows user name, wherever it is part of a folder path (such as C:\\Users\\you\\...) and as the owner of the rclone and Bosun programs.",
            ["processes.json", "events.json", "logs/"]),
        new("programs",
            "The full command line and file location of every running rclone and Bosun program, and when each started.",
            ["processes.json", "summary.txt"]),
        new("messages",
            "The text of Bosun's health, start-up and mount-failure messages. They can quote host names, user names, folders and ports.",
            ["hosts.json", "health.json", "startup.json", "summary.txt"]),
        new("logs",
            "Bosun's own log for the last three days, including the messages ssh and rclone gave back. Those can name hosts, users, key files and folders or files on your hosts.",
            ["logs/"]),
        new("events",
            "Windows crash and hang reports from the last seven days that mention Bosun.exe or rclone.exe, with the program and module paths in them.",
            ["events.json"]),
        new("versions",
            "The versions of Windows, .NET, Bosun and rclone, and the time the bundle was made.",
            ["version.txt", "summary.txt"]),
        new("bootstrap-failures",
            "If Bosun once failed while starting up, the end of the file that records it, which can include folders and names.",
            ["bootstrap-failures.log"]),
    ];

    /// <summary>What Bosun takes out. Each entry is something a test plants and looks for.</summary>
    internal static readonly IReadOnlyList<Detail> Removed =
    [
        new("rc-credential",
            "The temporary user name and password Bosun makes for rclone's remote-control port, wherever they appear, including in the command line of a running rclone.",
            []),
        new("secret-settings",
            "The value of any hosts.toml setting whose name contains pass, password, secret, token, credential or key_material, including one on a line inside a table or after a # sign.",
            []),
        new("private-keys",
            "Private key blocks.",
            []),
        new("web-credentials",
            "Bearer tokens, Cloudflare Access headers (client id, client secret, JWT assertion), the Cloudflare login cookie, any JWT, and the user name and password part of web addresses.",
            []),
        new("named-values",
            "In logs and messages, the value written after a name that contains pass, password, secret, token, credential or an api, access, private or secret key.",
            []),
    ];

    /// <summary>Things the bundle never reads.</summary>
    internal const string NeverCollected =
        "The contents of your SSH key files, your passwords, the environment variables of any program, and the names or contents of the files on your hosts or drives.";

    internal const string Limits =
        "Removal works by looking for patterns, so it cannot know about a secret that does not look like one. A password typed into a comment or a note, with no name beside it, stays. Removed text is replaced by ***. A line Bosun could not finish checking in time is removed and replaced by a short notice.";

    /// <summary>The section, ready to put in <c>summary.txt</c>.</summary>
    internal static string Render(int bundlesKept)
    {
        var s = new StringBuilder();
        s.AppendLine("PRIVACY: WHAT THIS ZIP TELLS A READER ABOUT YOU AND YOUR PC");
        Wrap(s, "  ",
            "Read this before you share the zip. It is NOT anonymous. Bosun removes passwords, keys and tokens (see REMOVED). " +
            "It keeps the personal details under STILL IN THE ZIP, because they are needed to find the fault. " +
            "If you do not want one shared, do not share the zip, or open the file named beside it and take that detail out first.");
        s.AppendLine();
        s.AppendLine("STILL IN THE ZIP");
        foreach (var detail in Kept)
        {
            Wrap(s, "  - ", detail.What, "    ");
            s.AppendLine($"      found in: {string.Join(", ", detail.Files)}");
        }

        s.AppendLine();
        s.AppendLine("REMOVED (replaced by ***)");
        foreach (var detail in Removed)
        {
            Wrap(s, "  - ", detail.What, "    ");
        }

        s.AppendLine();
        s.AppendLine("NEVER COLLECTED");
        Wrap(s, "  ", NeverCollected);
        s.AppendLine();
        s.AppendLine("LIMITS");
        Wrap(s, "  ", Limits);
        s.AppendLine();
        s.AppendLine("OLD BUNDLES");
        Wrap(s, "  ",
            $"Bosun keeps the {bundlesKept} newest bundles in the folder this zip is in and deletes older ones each time it writes a new one. " +
            "It deletes only files named like this one, and nothing else.");
        return s.ToString();
    }

    private static void Wrap(StringBuilder s, string firstIndent, string text, string? continuationIndent = null)
    {
        const int width = 100;
        var indent = firstIndent;
        var continuation = continuationIndent ?? firstIndent;
        var line = new StringBuilder(indent);
        var empty = true;
        foreach (var word in text.Split(' '))
        {
            if (!empty && line.Length + 1 + word.Length > width)
            {
                s.AppendLine(line.ToString());
                line.Clear().Append(continuation);
                empty = true;
            }

            if (!empty)
            {
                line.Append(' ');
            }

            line.Append(word);
            empty = false;
        }

        s.AppendLine(line.ToString());
    }
}
