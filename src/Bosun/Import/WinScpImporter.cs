using System.Globalization;

namespace Bosun.Import;

/// <summary>
/// Reads WinSCP's saved sites, from the registry
/// (<c>HKCU\Software\Martin Prikryl\WinSCP 2\Sessions\&lt;name&gt;</c>) or from a <c>WinSCP.ini</c>
/// (<c>[Sessions\&lt;name&gt;]</c> sections) (bs-coy8.1). Checked against WinSCP's source
/// (<c>SessionData.cpp</c>, <c>HierarchicalStorage.cpp</c>, <c>Common.cpp</c>, upstream
/// winscp/winscp master):
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Session names and string values are stored with PuTTY's <c>%XX</c> escaping
/// (<c>MungeStr</c>/<c>UnMungeStr</c>, UTF-8 behind a byte order mark); numbers are plain.</item>
/// <item>A value equal to WinSCP's factory default is not saved at all (<c>WRITE_DATA_EX</c> deletes
/// it), so a missing <c>PortNumber</c> is 22 and a missing <c>FSProtocol</c> is 1 (SFTP, the
/// <c>TSessionData::DefaultSettings</c> value). The enum is SCP 0, SFTP 1, SFTP-only 2, FTP 5,
/// WebDAV 6, S3 7.</item>
/// <item>WinSCP expands <c>%VAR%</c> in the host name, user name and key file when it connects
/// (<c>ExpandEnvironmentVariables</c>), so this does the same; no other source here does.</item>
/// <item>The session named <c>Default Settings</c>, workspaces (<c>IsWorkspace</c>) and hidden
/// sessions (<c>_!_</c> prefix) are not sites and are left out. A name with <c>/</c> is a folder
/// path and is kept as the label.</item>
/// </list>
/// WinSCP's master password protects only saved passwords, which this never reads: the values read
/// are <c>HostName</c>, <c>PortNumber</c>, <c>UserName</c>, <c>PublicKeyFile</c>, <c>FSProtocol</c>,
/// <c>RemoteDirectory</c>, <c>IsWorkspace</c>, <c>ProxyMethod</c> and <c>Tunnel</c>, by name.
/// </remarks>
public sealed class WinScpImporter(
    IRegistryKeyReader registry,
    IImportFiles files,
    Func<string, string?>? getEnvironmentVariable = null)
{
    public const string SessionsKey = @"Software\Martin Prikryl\WinSCP 2\Sessions";
    public const int MaxIniBytes = 8 * 1024 * 1024;
    private const string DefaultSettings = "Default Settings";
    private const string HiddenPrefix = "_!_";
    private const int MaxSessions = 2000;

    private static readonly string[] StringValues = ["HostName", "UserName", "PublicKeyFile", "RemoteDirectory"];
    private static readonly string[] NumberValues = ["PortNumber", "FSProtocol", "IsWorkspace", "ProxyMethod", "Tunnel"];

    private readonly Func<string, string?> _env = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;

    public Task<ImportListing> ListRegistryAsync(CancellationToken cancellationToken) =>
        Task.Run(() => ListRegistry(cancellationToken), cancellationToken);

    public ImportListing ListRegistry(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string>? names;
        try
        {
            names = registry.GetSubKeyNames(SessionsKey);
        }
        catch (ImportReadException ex)
        {
            return ImportListing.Failed("WinSCP's saved sites could not be read: " + ex.Message);
        }

        if (names is null)
        {
            return ImportListing.Failed("WinSCP has no saved sites in the registry (its key was not found).", notFound: true);
        }

        var sessions = new List<(string Name, Dictionary<string, string> Values)>();
        try
        {
            foreach (var rawName in names)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = RegistryKeyEscaping.Unescape(rawName);
                if (!IsSite(name))
                {
                    continue;
                }

                var keyPath = SessionsKey + "\\" + rawName;
                var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var valueName in StringValues)
                {
                    if (registry.ReadString(keyPath, valueName) is { } text)
                    {
                        values[valueName] = text;
                    }
                }

                foreach (var valueName in NumberValues)
                {
                    if (registry.ReadInt(keyPath, valueName) is { } number)
                    {
                        values[valueName] = number.ToString(CultureInfo.InvariantCulture);
                    }
                }

                sessions.Add((name, values));
            }
        }
        catch (ImportReadException ex)
        {
            return ImportListing.Failed("WinSCP's saved sites could not be read: " + ex.Message);
        }

        return Build(sessions);
    }

    public async Task<ImportListing> ListIniAsync(string iniPath, CancellationToken cancellationToken)
    {
        var read = await files.ReadTextAsync(iniPath, MaxIniBytes, cancellationToken).ConfigureAwait(false);
        switch (read.Status)
        {
            case ImportFileStatus.NotFound:
                return ImportListing.Failed("WinSCP's settings file (WinSCP.ini) was not found.", notFound: true);
            case ImportFileStatus.TooLarge:
                return ImportListing.Failed("WinSCP's settings file is larger than 8 MB, so it was not read.");
            case ImportFileStatus.Unreadable:
                return ImportListing.Failed("WinSCP's settings file could not be read.");
        }

        return await Task.Run(() => ParseIni(read.Text!), cancellationToken).ConfigureAwait(false);
    }

    internal ImportListing ParseIni(string text)
    {
        var wanted = new HashSet<string>(StringValues.Concat(NumberValues), StringComparer.OrdinalIgnoreCase);
        const string prefix = @"Sessions\";
        var (sections, truncated, anySection) = IniSections.Parse(
            text,
            "=",
            name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && name.IndexOf('\\', prefix.Length) < 0,
            wanted,
            stripBackticks: false);

        if (!anySection)
        {
            return ImportListing.Failed("That file is not a WinSCP settings file (it has no sections).");
        }

        var sessions = new List<(string Name, Dictionary<string, string> Values)>();
        foreach (var section in sections)
        {
            var name = RegistryKeyEscaping.Unescape(section.Name[prefix.Length..]);
            if (IsSite(name))
            {
                sessions.Add((name, section.Values));
            }
        }

        var listing = Build(sessions);
        if (truncated)
        {
            listing = listing with { Notices = [.. listing.Notices, "Only the first sites in the file were read."] };
        }

        return listing;
    }

    private static bool IsSite(string name) =>
        name.Length > 0
        && !string.Equals(name, DefaultSettings, StringComparison.Ordinal)
        && !name.StartsWith(HiddenPrefix, StringComparison.Ordinal);

    // The string values arrive as stored, i.e. still escaped (Text unescapes them), from both stores.
    private ImportListing Build(List<(string Name, Dictionary<string, string> Values)> sessions)
    {
        var connections = new List<ImportedConnection>();
        var notices = new List<string>();
        foreach (var (name, values) in sessions.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (Number(values, "IsWorkspace") is { } workspace && workspace != 0)
            {
                continue;
            }

            if (connections.Count >= MaxSessions)
            {
                notices.Add($"Only the first {MaxSessions} sites were read.");
                break;
            }

            connections.Add(ToConnection(name, values));
        }

        if (connections.Count == 0)
        {
            notices.Add("WinSCP has no saved sites.");
        }

        return new ImportListing { Connections = connections, Notices = notices };
    }

    private ImportedConnection ToConnection(string name, Dictionary<string, string> values)
    {
        var protocol = Number(values, "FSProtocol") ?? 1;
        if (protocol is not (0 or 1 or 2))
        {
            return ImportedConnectionFactory.Unusable(
                ImportSource.WinScp, name, $"It does not use SSH ({ProtocolName(protocol)}); Bosun mounts over SFTP.");
        }

        var notices = new List<string>();
        if (protocol == 0)
        {
            notices.Add("It is set to SCP only; the server may not offer SFTP, which Bosun's mount needs.");
        }

        var host = Expand(Text(values, "HostName"));
        var user = Expand(Text(values, "UserName"));
        if (host is not null)
        {
            // TSessionData::SetHostName: a host name of user@host sets the user from the part before
            // the last '@' (WinSCP's import of PuTTY sessions relies on it).
            var at = host.LastIndexOf('@');
            if (at >= 0)
            {
                var embeddedUser = host[..at];
                host = host[(at + 1)..];
                if (embeddedUser.Length > 0)
                {
                    user = embeddedUser;
                }
            }
        }

        var keyFile = Expand(Text(values, "PublicKeyFile"));
        if (string.IsNullOrWhiteSpace(keyFile))
        {
            notices.Add(ImportNotices.NoKeyFile);
        }

        var remoteFolder = Text(values, "RemoteDirectory")?.Trim();
        if (!string.IsNullOrEmpty(remoteFolder) && remoteFolder[0] == '~')
        {
            notices.Add("Its start folder is relative to the home folder (~), which Bosun leaves as the default, so it was left out.");
            remoteFolder = null;
        }

        if (Number(values, "ProxyMethod") is > 0 || Number(values, "Tunnel") is > 0)
        {
            notices.Add(ImportNotices.Proxy);
        }

        return ImportedConnectionFactory.Create(
            ImportSource.WinScp, name, host, Number(values, "PortNumber") ?? 22, user, keyFile, remoteFolder, notices);
    }

    private static string ProtocolName(int protocol) => protocol switch
    {
        5 => "FTP",
        6 => "WebDAV",
        7 => "S3",
        _ => "protocol " + protocol.ToString(CultureInfo.InvariantCulture),
    };

    private static string? Text(Dictionary<string, string> values, string name) =>
        values.TryGetValue(name, out var raw) ? RegistryKeyEscaping.Unescape(raw) : null;

    private static int? Number(Dictionary<string, string> values, string name) =>
        values.TryGetValue(name, out var raw)
        && int.TryParse(raw.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;

    private string? Expand(string? text) => text is null ? null : EnvironmentVariableExpander.Expand(text, _env);
}
