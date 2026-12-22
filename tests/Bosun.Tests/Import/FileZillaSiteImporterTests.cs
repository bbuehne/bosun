using System.Text;
using System.Text.Json;
using Bosun.Import;

namespace Bosun.Tests.Import;

/// <summary><see cref="FileZillaSiteImporter"/> (bs-coy8.1). All content is made up; nothing reads a real
/// FileZilla folder.</summary>
public sealed class FileZillaSiteImporterTests
{
    private const string Path = @"X:\fake\sitemanager.xml";

    private static string Server(
        string host = "nas.example.test", string port = "22", string protocol = "1", string logon = "5",
        string? user = "alice", string? keyfile = @"C:\keys\nas.ppk", string? remoteDir = null, string? name = "NAS",
        string extra = "")
    {
        var sb = new StringBuilder("<Server>");
        sb.Append("<Host>").Append(host).Append("</Host><Port>").Append(port).Append("</Port>");
        sb.Append("<Protocol>").Append(protocol).Append("</Protocol><Type>0</Type>");
        if (user is not null) sb.Append("<User>").Append(user).Append("</User>");
        sb.Append("<Pass encoding=\"base64\">U0VDUkVULVBBU1NXT1JE</Pass>");
        sb.Append("<Logontype>").Append(logon).Append("</Logontype>");
        if (keyfile is not null) sb.Append("<Keyfile>").Append(keyfile).Append("</Keyfile>");
        sb.Append("<TimezoneOffset>0</TimezoneOffset><BypassProxy>0</BypassProxy>");
        if (name is not null) sb.Append("<Name>").Append(name).Append("</Name>");
        sb.Append("<Comments>SECRET-COMMENT</Comments><LocalDir /><RemoteDir>").Append(remoteDir).Append("</RemoteDir>");
        sb.Append("<SyncBrowsing>0</SyncBrowsing>").Append(extra).Append("</Server>");
        return sb.ToString();
    }

    private static string Doc(string servers) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<FileZilla3 version=\"3.72.1\" platform=\"windows\"><Servers>"
        + servers + "</Servers></FileZilla3>";

    private static Task<ImportListing> List(string xml) =>
        new FileZillaSiteImporter(new FakeImportFiles().Add(Path, xml)).ListAsync(Path, CancellationToken.None);

    [Fact]
    public async Task List_ReadsAKeyFileSite()
    {
        var listing = await List(Doc(Server(port: "2222", remoteDir: "1 0 4 home 5 alice")));

        Assert.True(listing.Succeeded);
        var site = Assert.Single(listing.Connections);
        Assert.True(site.IsUsable);
        Assert.Equal(ImportSource.FileZilla, site.Source);
        Assert.Equal("NAS", site.Label);
        Assert.Equal("nas.example.test", site.Hostname);
        Assert.Equal(2222, site.Port);
        Assert.Equal("alice", site.User);
        Assert.Equal(@"C:\keys\nas.ppk", site.KeyFilePath);
        Assert.True(site.KeyFileNeedsConversion);
        Assert.Equal("/home/alice", site.RemoteFolder);
        Assert.Empty(site.Notices);
    }

    [Fact]
    public void ServerFields_NeverIncludeAPasswordAccountOrComment()
    {
        Assert.DoesNotContain(FileZillaSiteImporter.ServerFields, f => f is "Pass" or "Account" or "Comments" or "Passphrase");
    }

    [Fact]
    public async Task List_NeverReturnsAPasswordOrAComment()
    {
        var listing = await List(Doc(Server(logon: "1", keyfile: null)));

        var dump = JsonSerializer.Serialize(listing);
        Assert.DoesNotContain("SECRET", dump);
        Assert.DoesNotContain("U0VDUkVULVBBU1NXT1JE", dump);
    }

    [Fact]
    public async Task List_FollowsNestedFolders_AndPutsTheFolderPathInTheLabel()
    {
        var xml = Doc(
            Server(name: "Top")
            + "<Folder expanded=\"1\">Work\n"
            + Server(name: "Build box")
            + "<Folder>Inner\n" + Server(name: "Deep") + "</Folder>"
            + Server(name: "After inner")
            + "</Folder>"
            + Server(name: "Last"));

        var listing = await List(xml);

        Assert.Equal(
            ["Top", "Work / Build box", "Work / Inner / Deep", "Work / After inner", "Last"],
            listing.Connections.Select(c => c.Label).ToArray());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("4")]
    [InlineData("7")]
    public async Task List_SkipsASiteThatIsNotSftp_WithAReason(string protocol)
    {
        var listing = await List(Doc(Server(protocol: protocol)));

        var site = Assert.Single(listing.Connections);
        Assert.False(site.IsUsable);
        Assert.Contains("not an SFTP site", site.UnusableReason);
        Assert.Null(site.Hostname);
    }

    [Fact]
    public async Task List_IgnoresTheKeyfile_WhenTheLogonIsNotKeyBased_AndSaysSo()
    {
        var listing = await List(Doc(Server(logon: "1")));

        var site = Assert.Single(listing.Connections);
        Assert.True(site.IsUsable);
        Assert.Null(site.KeyFilePath);
        Assert.Contains(site.Notices, n => n.Contains("key file"));
    }

    [Fact]
    public async Task List_NoticesAKeyLogonWithoutAKeyFile()
    {
        var listing = await List(Doc(Server(keyfile: null)));

        var site = Assert.Single(listing.Connections);
        Assert.Null(site.KeyFilePath);
        Assert.NotEmpty(site.Notices);
    }

    [Theory]
    [InlineData("2 0 4 home")]       // not a Unix path type
    [InlineData("/home/alice")]      // not the encoding at all
    [InlineData("1 0 9 home")]       // length lies
    public async Task List_LeavesARemoteDirEmpty_WhenItCannotBeDecodedWithCertainty(string remoteDir)
    {
        var listing = await List(Doc(Server(remoteDir: remoteDir)));

        var site = Assert.Single(listing.Connections);
        Assert.True(site.IsUsable);
        Assert.Null(site.RemoteFolder);
        Assert.Contains(site.Notices, n => n.Contains("start folder"));
    }

    [Fact]
    public async Task List_AnEmptyRemoteDirIsNotANotice()
    {
        var site = Assert.Single((await List(Doc(Server(remoteDir: null)))).Connections);

        Assert.Null(site.RemoteFolder);
        Assert.Empty(site.Notices);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("abc")]
    [InlineData("")]
    public async Task List_SkipsASiteWithABadPort(string port)
    {
        var site = Assert.Single((await List(Doc(Server(port: port)))).Connections);

        Assert.False(site.IsUsable);
    }

    [Fact]
    public async Task List_SkipsASiteWithABadHostName_AndUsesTheHostWhenThereIsNoName()
    {
        var listing = await List(Doc(Server(host: "bad host", name: null) + Server(host: "ok.example.test", name: null)));

        Assert.False(listing.Connections[0].IsUsable);
        Assert.Equal("ok.example.test", listing.Connections[1].Label);
        Assert.True(listing.Connections[1].IsUsable);
    }

    [Fact]
    public async Task List_ReadsAnElementWithEntityEscapesAndCData()
    {
        var listing = await List(Doc(Server(name: "<![CDATA[A & B]]>", user: "al&#105;ce")));

        var site = Assert.Single(listing.Connections);
        Assert.Equal("A & B", site.Label);
        Assert.Equal("alice", site.User);
    }

    [Fact]
    public async Task List_AnEmptySiteListIsASuccessWithANotice()
    {
        var listing = await List(Doc(string.Empty));

        Assert.True(listing.Succeeded);
        Assert.Empty(listing.Connections);
        Assert.NotEmpty(listing.Notices);
    }

    [Theory]
    [InlineData("not xml at all")]
    [InlineData("<FileZilla3><Servers><Server>")]
    [InlineData("<OtherRoot><Servers/></OtherRoot>")]
    [InlineData("")]
    public async Task List_AMalformedOrForeignFileIsAFailure_NotAnException(string xml)
    {
        var listing = await List(xml);

        Assert.False(listing.Succeeded);
        Assert.Empty(listing.Connections);
        Assert.False(string.IsNullOrWhiteSpace(listing.Failure));
    }

    [Theory]
    [InlineData("<!ENTITY x SYSTEM \"file:///C:/Windows/win.ini\">")]
    [InlineData("<!ENTITY x \"harmless text\">")]
    public async Task List_ProhibitsDtds_SoNoEntityIsEverExpandedOrFetched(string declaration)
    {
        var body = Doc(Server(name: "&x;")).Split('\n')[1];

        var listing = await List("<?xml version=\"1.0\"?><!DOCTYPE FileZilla3 [" + declaration + "]>" + body);

        Assert.False(listing.Succeeded);
        Assert.Empty(listing.Connections);
    }

    [Theory]
    [InlineData(ImportFileStatus.NotFound, "not found")]
    [InlineData(ImportFileStatus.TooLarge, "larger")]
    [InlineData(ImportFileStatus.Unreadable, "could not be read")]
    public async Task List_ReportsAFileThatCannotBeRead(ImportFileStatus status, string expected)
    {
        var importer = new FileZillaSiteImporter(new FakeImportFiles().AddStatus(Path, status));

        var listing = await importer.ListAsync(Path, CancellationToken.None);

        Assert.False(listing.Succeeded);
        Assert.Contains(expected, listing.Failure);
    }

    [Fact]
    public async Task List_StopsAtTheEntryLimit_AndSaysSo()
    {
        var servers = string.Concat(Enumerable.Range(0, FileZillaSiteImporter.MaxEntries + 3).Select(i => Server(name: "S" + i)));

        var listing = await List(Doc(servers));

        Assert.Equal(FileZillaSiteImporter.MaxEntries, listing.Connections.Count);
        Assert.Contains(listing.Notices, n => n.Contains("first"));
    }

    [Fact]
    public async Task List_RefusesAbsurdFolderNesting()
    {
        var xml = Doc(string.Concat(Enumerable.Repeat("<Folder>f\n", 60)) + Server() + string.Concat(Enumerable.Repeat("</Folder>", 60)));

        var listing = await List(xml);

        Assert.False(listing.Succeeded);
    }
}
