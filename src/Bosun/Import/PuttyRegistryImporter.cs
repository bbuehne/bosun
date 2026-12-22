

namespace Bosun.Import;

/// <summary>
/// Reads PuTTY's saved sessions from <c>HKCU\Software\SimonTatham\PuTTY\Sessions</c> (bs-coy8.1).
/// Each sub-key is one session, named with PuTTY's <c>%XX</c> escaping (verified against upstream
/// <c>escape_registry_key</c>); its values <c>HostName</c> (which can be <c>user@host</c>),
/// <c>PortNumber</c>, <c>UserName</c>, <c>PublicKeyFile</c>, <c>Protocol</c> and <c>ProxyMethod</c> are
/// read by name, and nothing else: PuTTY keeps no password in a session, and this reader could not
/// reach one anyway.
/// </summary>
/// <remarks>
/// Only sessions whose <c>Protocol</c> is <c>ssh</c> become hosts; others are listed as unusable so the
/// user sees they were found. <c>Default Settings</c> is PuTTY's template, not a session, and is left
/// out. PuTTY itself does not expand <c>%VAR%</c> in a key path, so neither does this. A key is
/// normally a <c>.ppk</c> file, which the result flags as needing conversion.
/// </remarks>
public sealed class PuttyRegistryImporter(IRegistryKeyReader registry)
{
    public const string SessionsKey = @"Software\SimonTatham\PuTTY\Sessions";
    private const string DefaultSettings = "Default Settings";
    private const int MaxSessions = 2000;

    public Task<ImportListing> ListAsync(CancellationToken cancellationToken) =>
        Task.Run(() => List(cancellationToken), cancellationToken);

    public ImportListing List(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string>? names;
        try
        {
            names = registry.GetSubKeyNames(SessionsKey);
        }
        catch (ImportReadException ex)
        {
            return ImportListing.Failed("PuTTY's saved sessions could not be read: " + ex.Message);
        }

        if (names is null)
        {
            return ImportListing.Failed("PuTTY has no saved sessions on this account (its registry key was not found).", notFound: true);
        }

        var connections = new List<ImportedConnection>();
        var notices = new List<string>();
        try
        {
            foreach (var rawName in names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = RegistryKeyEscaping.Unescape(rawName);
                if (string.Equals(name, DefaultSettings, StringComparison.Ordinal))
                {
                    continue;
                }

                if (connections.Count >= MaxSessions)
                {
                    notices.Add($"Only the first {MaxSessions} sessions were read.");
                    break;
                }

                connections.Add(ReadSession(name, SessionsKey + "\\" + rawName));
            }
        }
        catch (ImportReadException ex)
        {
            return ImportListing.Failed("PuTTY's saved sessions could not be read: " + ex.Message);
        }

        if (connections.Count == 0)
        {
            notices.Add("PuTTY has no saved sessions.");
        }

        return new ImportListing { Connections = connections, Notices = notices };
    }

    private ImportedConnection ReadSession(string name, string keyPath)
    {
        var protocol = registry.ReadString(keyPath, "Protocol");
        if (!string.Equals(protocol?.Trim(), "ssh", StringComparison.OrdinalIgnoreCase))
        {
            return ImportedConnectionFactory.Unusable(
                ImportSource.Putty,
                name,
                string.IsNullOrWhiteSpace(protocol)
                    ? "It records no protocol."
                    : $"It is a '{ImportedConnectionFactory.Shown(protocol)}' session, not SSH.");
        }

        var hostName = registry.ReadString(keyPath, "HostName")?.Trim();
        var user = registry.ReadString(keyPath, "UserName");
        if (hostName is not null)
        {
            // The host name box accepts user@host (PuTTY's own command line splits at the last '@', and
            // WinSCP's import of a PuTTY session does the same); the part before wins, as in WinSCP.
            var at = hostName.LastIndexOf('@');
            if (at >= 0)
            {
                var embeddedUser = hostName[..at];
                hostName = hostName[(at + 1)..];
                if (embeddedUser.Length > 0)
                {
                    user = embeddedUser;
                }
            }
        }

        var port = registry.ReadInt(keyPath, "PortNumber") ?? 22;
        var keyFile = registry.ReadString(keyPath, "PublicKeyFile");

        var notices = new List<string>();
        if (string.IsNullOrWhiteSpace(keyFile))
        {
            notices.Add(ImportNotices.NoKeyFile);
        }

        if (registry.ReadInt(keyPath, "ProxyMethod") is > 0)
        {
            notices.Add(ImportNotices.Proxy);
        }

        return ImportedConnectionFactory.Create(
            ImportSource.Putty, name, hostName, port, user, keyFile, remoteFolder: null, notices);
    }

}
