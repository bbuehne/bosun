using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;

namespace Bosun.Import;

/// <summary>
/// Reads FileZilla's <c>sitemanager.xml</c> (bs-coy8.1). Facts checked against FileZilla 3.72.1
/// (<c>xml_file.cpp</c> <c>GetServer</c>, <c>xmlfunctions.cpp</c> <c>SetServer</c>,
/// <c>site_manager.cpp</c> <c>Load</c>, <c>server.h</c>): a <c>Server</c> element holds <c>Host</c>,
/// <c>Port</c>, <c>Protocol</c> (1 is SFTP), <c>User</c>, <c>Logontype</c> (5 is "key file"),
/// <c>Keyfile</c>, <c>RemoteDir</c> and <c>Name</c>; <c>Folder</c> elements nest, and a folder's name
/// is its text.
/// </summary>
/// <remarks>
/// A saved password is in a <c>Pass</c> element (base64 or encrypted, <c>Account</c> for some
/// protocols). This reader never reads those elements or <c>Comments</c>: every element it has no use
/// for is skipped unread, and nothing but the eight named ones is kept. The XML is parsed with DTDs
/// prohibited and no external resolver, with a size limit, and an entry limit; bad XML is a failure
/// result, never an exception.
/// </remarks>
public sealed class FileZillaSiteImporter(IImportFiles files)
{
    public const int MaxFileBytes = 8 * 1024 * 1024;
    public const int MaxEntries = 5000;
    private const int MaxFolderDepth = 32;

    private const int SftpProtocol = 1;
    private const int KeyFileLogonType = 5;

    // The only elements of a Server this reader opens. Pass, Account and Comments are not among them
    // and must never be (a test pins that).
    internal static readonly IReadOnlySet<string> ServerFields = new HashSet<string>(StringComparer.Ordinal)
    {
        "Host", "Port", "Protocol", "User", "Logontype", "Keyfile", "RemoteDir", "Name",
    };

    public async Task<ImportListing> ListAsync(string siteManagerPath, CancellationToken cancellationToken)
    {
        var read = await files.ReadTextAsync(siteManagerPath, MaxFileBytes, cancellationToken).ConfigureAwait(false);
        switch (read.Status)
        {
            case ImportFileStatus.NotFound:
                return ImportListing.Failed("FileZilla's site list (sitemanager.xml) was not found.", notFound: true);
            case ImportFileStatus.TooLarge:
                return ImportListing.Failed("FileZilla's site list is larger than 8 MB, so it was not read.");
            case ImportFileStatus.Unreadable:
                return ImportListing.Failed("FileZilla's site list could not be read.");
        }

        return Parse(read.Text!);
    }

    internal static ImportListing Parse(string xml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxFileBytes,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = false,
        };

        var connections = new List<ImportedConnection>();
        var notices = new List<string>();
        var sawRoot = false;
        try
        {
            using var stringReader = new StringReader(xml);
            using var reader = XmlReader.Create(stringReader, settings);

            var folders = new List<string>();
            var folderDepths = new List<int>(); // reader depth of each open Folder element
            var truncated = false;
            var inServers = false;
            var advanced = false; // true when a helper already moved the reader onto the next node

            while (advanced || reader.Read())
            {
                advanced = false;

                if (reader.NodeType == XmlNodeType.Element && reader.Depth == 0)
                {
                    if (reader.Name != "FileZilla3")
                    {
                        return ImportListing.Failed("That file is not a FileZilla site list.");
                    }

                    sawRoot = true;
                }
                else if (reader.NodeType == XmlNodeType.Element && reader.Depth == 1 && reader.Name == "Servers")
                {
                    inServers = !reader.IsEmptyElement;
                }
                else if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == 1 && reader.Name == "Servers")
                {
                    inServers = false;
                }
                else if (!inServers)
                {
                    // Only the Servers element's contents are sites.
                }
                else if (reader.NodeType == XmlNodeType.Element && reader.Name == "Folder")
                {
                    if (!reader.IsEmptyElement)
                    {
                        if (folderDepths.Count >= MaxFolderDepth)
                        {
                            return ImportListing.Failed("FileZilla's site list nests folders too deeply to read.");
                        }

                        folderDepths.Add(reader.Depth);
                        folders.Add(string.Empty);
                    }
                }
                else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA
                    && folderDepths.Count > 0 && reader.Depth == folderDepths[^1] + 1 && folders[^1].Length == 0)
                {
                    folders[^1] = ImportedConnectionFactory.CleanText(reader.Value, 100);
                }
                else if (reader.NodeType == XmlNodeType.EndElement && reader.Name == "Folder"
                    && folderDepths.Count > 0 && reader.Depth == folderDepths[^1])
                {
                    folderDepths.RemoveAt(folderDepths.Count - 1);
                    folders.RemoveAt(folders.Count - 1);
                }
                else if (reader.NodeType == XmlNodeType.Element && reader.Name == "Server")
                {
                    if (connections.Count >= MaxEntries)
                    {
                        truncated = true;
                        reader.Skip();
                    }
                    else
                    {
                        connections.Add(ReadServer(reader, folders));
                    }

                    advanced = true;
                }
            }

            if (truncated)
            {
                notices.Add($"Only the first {MaxEntries} sites were read.");
            }
        }
        catch (XmlException)
        {
            return ImportListing.Failed("FileZilla's site list is not valid XML (or uses a feature Bosun does not read).");
        }

        if (!sawRoot)
        {
            return ImportListing.Failed("That file is not a FileZilla site list.");
        }

        if (connections.Count == 0)
        {
            notices.Add("FileZilla's site list has no saved sites.");
        }

        return new ImportListing { Connections = connections, Notices = notices };
    }

    // Reads one <Server> element, keeping only ServerFields, and leaves the reader just past it.
    private static ImportedConnection ReadServer(XmlReader reader, List<string> folders)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var serverDepth = reader.Depth;
        if (!reader.IsEmptyElement)
        {
            reader.Read();
            while (!(reader.NodeType == XmlNodeType.EndElement && reader.Depth == serverDepth))
            {
                if (reader.NodeType == XmlNodeType.Element && ServerFields.Contains(reader.Name))
                {
                    fields[reader.Name] = ReadText(reader);
                }
                else if (reader.NodeType == XmlNodeType.Element)
                {
                    reader.Skip(); // Pass, Account, Comments, bookmarks...: never read.
                }
                else if (!reader.Read())
                {
                    break;
                }
            }
        }

        reader.Read(); // past the end tag (or the empty element)

        fields.TryGetValue("Name", out var name);
        fields.TryGetValue("Host", out var host);
        var folderPrefix = string.Join(" / ", folders.Where(f => f.Length > 0));
        var shownName = string.IsNullOrWhiteSpace(name) ? host : name;
        var label = folderPrefix.Length > 0 ? folderPrefix + " / " + shownName : shownName;

        if (!fields.TryGetValue("Protocol", out var protocolText)
            || !int.TryParse(protocolText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var protocol))
        {
            return ImportedConnectionFactory.Unusable(ImportSource.FileZilla, label, "It has no protocol.");
        }

        if (protocol != SftpProtocol)
        {
            return ImportedConnectionFactory.Unusable(
                ImportSource.FileZilla, label, "It is not an SFTP site (FileZilla protocol " + protocol + "); Bosun mounts over SFTP.");
        }

        if (!fields.TryGetValue("Port", out var portText)
            || !int.TryParse(portText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
        {
            return ImportedConnectionFactory.Unusable(ImportSource.FileZilla, label, "It has no valid port.");
        }

        var logonType = fields.TryGetValue("Logontype", out var logonText)
            && int.TryParse(logonText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLogon)
                ? parsedLogon
                : -1;

        var notices = new List<string>();
        string? keyFile = null;
        if (logonType == KeyFileLogonType)
        {
            fields.TryGetValue("Keyfile", out keyFile);
            if (string.IsNullOrWhiteSpace(keyFile))
            {
                notices.Add("It logs in with a key file but names none; choose one in the form.");
            }
        }
        else
        {
            notices.Add("It does not log in with a key file; Bosun uses key files only, so choose one in the form.");
        }

        fields.TryGetValue("RemoteDir", out var remoteDirText);
        string? remoteFolder = null;
        if (!string.IsNullOrWhiteSpace(remoteDirText))
        {
            remoteFolder = FileZillaServerPath.Decode(remoteDirText.Trim());
            if (remoteFolder is null)
            {
                notices.Add("Its start folder is stored in a form Bosun cannot read with certainty, so it was left out.");
            }
        }

        fields.TryGetValue("User", out var user);
        return ImportedConnectionFactory.Create(
            ImportSource.FileZilla, label, host, port, user, keyFile, remoteFolder, notices);
    }

    // The text of the current element (which may have nested elements, whose text is ignored); leaves
    // the reader just past the element's end tag.
    private static string ReadText(XmlReader reader)
    {
        if (reader.IsEmptyElement)
        {
            reader.Read();
            return string.Empty;
        }

        var depth = reader.Depth;
        var text = new StringBuilder();
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth)
            {
                break;
            }

            if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace
                or XmlNodeType.Whitespace && reader.Depth == depth + 1)
            {
                text.Append(reader.Value);
            }
        }

        reader.Read();
        return text.ToString();
    }
}
