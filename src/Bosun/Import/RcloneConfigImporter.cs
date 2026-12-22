using System.Globalization;
using System.IO;

namespace Bosun.Import;

/// <summary>
/// Reads the sftp remotes out of an <c>rclone.conf</c> (bs-coy8.1). Option names are those of rclone's
/// sftp backend (<c>backend/sftp/sftp.go</c>): <c>host</c>, <c>user</c>, <c>port</c> (default 22),
/// <c>key_file</c>, and the two that change how it connects, <c>ssh</c> (an external ssh program) and
/// <c>key_use_agent</c>. The file is an ini that rclone reads with goconfig (keys end at <c>=</c> or
/// <c>:</c>); an encrypted one starts, after comments and blank lines, with <c>RCLONE_ENCRYPT_V0:</c>
/// (<c>fs/config/crypt.go</c>) and is refused: Bosun does not ask for the password.
/// </summary>
/// <remarks>
/// Only the named options are kept; <c>pass</c>, <c>key_pem</c>, <c>key_file_pass</c> and every other
/// line are dropped as they are read. Remotes whose name starts with <c>bosun-</c> are Bosun's own
/// copies of hosts it already has and are left out. rclone expands a leading <c>~</c> and
/// <c>$VAR</c>/<c>${VAR}</c> in <c>key_file</c> (<c>lib/env</c> <c>ShellExpand</c>); a leading
/// <c>~</c> is passed through (Bosun's identity_file takes it too), while a path with <c>$</c> is left
/// out with a notice rather than expanded here.
/// </remarks>
public sealed class RcloneConfigImporter(IImportFiles files)
{
    public const int MaxFileBytes = 8 * 1024 * 1024;
    private const int MaxRemotes = 2000;

    private static readonly HashSet<string> WantedKeys =
        new(["type", "host", "user", "port", "key_file", "ssh", "key_use_agent"], StringComparer.OrdinalIgnoreCase);

    public async Task<ImportListing> ListAsync(string rcloneConfigPath, CancellationToken cancellationToken)
    {
        var read = await files.ReadTextAsync(rcloneConfigPath, MaxFileBytes, cancellationToken).ConfigureAwait(false);
        switch (read.Status)
        {
            case ImportFileStatus.NotFound:
                return ImportListing.Failed("rclone's configuration file (rclone.conf) was not found.", notFound: true);
            case ImportFileStatus.TooLarge:
                return ImportListing.Failed("rclone's configuration file is larger than 8 MB, so it was not read.");
            case ImportFileStatus.Unreadable:
                return ImportListing.Failed("rclone's configuration file could not be read.");
        }

        var text = read.Text!;
        if (IsEncrypted(text, out var unsupportedVersion))
        {
            return ImportListing.Failed(unsupportedVersion
                ? "rclone's configuration file is encrypted with a version Bosun does not know."
                : "rclone's configuration file is encrypted; Bosun does not ask for its password, so it was not read.");
        }

        return await Task.Run(() => Parse(text), cancellationToken).ConfigureAwait(false);
    }

    internal static ImportListing Parse(string text)
    {
        var (sections, truncated, anySection) = IniSections.Parse(
            text, "=:", _ => true, WantedKeys, stripBackticks: true);
        if (!anySection)
        {
            return ImportListing.Failed("That file is not an rclone configuration (it has no remotes).");
        }

        var connections = new List<ImportedConnection>();
        var notices = new List<string>();
        foreach (var section in sections)
        {
            if (!section.Values.TryGetValue("type", out var type) || !string.Equals(type, "sftp", StringComparison.Ordinal))
            {
                continue;
            }

            if (Rclone.RcloneRemoteNaming.IsBosunRemoteName(section.Name))
            {
                continue;
            }

            if (connections.Count >= MaxRemotes)
            {
                notices.Add($"Only the first {MaxRemotes} remotes were read.");
                break;
            }

            connections.Add(ToConnection(section));
        }

        if (truncated)
        {
            notices.Add("Only the first remotes in the file were read.");
        }

        if (connections.Count == 0)
        {
            notices.Add("rclone.conf has no sftp remotes of its own.");
        }

        return new ImportListing { Connections = connections, Notices = notices };
    }

    private static ImportedConnection ToConnection(IniSection section)
    {
        section.Values.TryGetValue("host", out var host);
        section.Values.TryGetValue("user", out var user);

        var port = 22;
        if (section.Values.TryGetValue("port", out var portText) && !string.IsNullOrWhiteSpace(portText)
            && !int.TryParse(portText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port))
        {
            return ImportedConnectionFactory.Unusable(ImportSource.Rclone, section.Name, "Its port is not a number.");
        }

        var notices = new List<string>();
        section.Values.TryGetValue("key_file", out var keyFile);
        if (!string.IsNullOrWhiteSpace(keyFile) && keyFile.Contains('$'))
        {
            notices.Add("Its key file path uses an environment variable, which Bosun does not expand, so the path was left out.");
            keyFile = null;
        }

        if (string.IsNullOrWhiteSpace(keyFile))
        {
            notices.Add(ImportNotices.NoKeyFile);
        }

        if (section.Values.TryGetValue("ssh", out var ssh) && !string.IsNullOrWhiteSpace(ssh))
        {
            notices.Add("It connects through an external ssh program ('ssh' option); Bosun's mount uses its own connection instead.");
        }

        if (section.Values.TryGetValue("key_use_agent", out var agent) && IsTrue(agent))
        {
            notices.Add("It takes its key from ssh-agent; Bosun needs a key file.");
        }

        return ImportedConnectionFactory.Create(
            ImportSource.Rclone, section.Name, host, port, user, keyFile, remoteFolder: null, notices);
    }

    // Go's strconv.ParseBool true values, which is how rclone reads a bool option.
    private static bool IsTrue(string? value) =>
        value?.Trim() is "1" or "t" or "T" or "TRUE" or "true" or "True";

    private static bool IsEncrypted(string text, out bool unsupportedVersion)
    {
        unsupportedVersion = false;
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim().TrimStart('\uFEFF');
            if (trimmed.Length == 0 || trimmed[0] is ';' or '#')
            {
                continue;
            }

            if (trimmed == "RCLONE_ENCRYPT_V0:")
            {
                return true;
            }

            if (trimmed.StartsWith("RCLONE_ENCRYPT_V", StringComparison.Ordinal))
            {
                unsupportedVersion = true;
                return true;
            }

            return false;
        }

        return false;
    }
}
