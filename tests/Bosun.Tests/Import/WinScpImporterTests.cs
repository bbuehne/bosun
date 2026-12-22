using System.Text.Json;
using Bosun.Import;

namespace Bosun.Tests.Import;

/// <summary><see cref="WinScpImporter"/> (bs-coy8.1), registry and WinSCP.ini, with made-up data.</summary>
public sealed class WinScpImporterTests
{
    private const string IniPath = @"X:\fake\WinSCP.ini";

    private static string Key(string escapedName) => WinScpImporter.SessionsKey + "\\" + escapedName;

    private static FakeRegistry Registry() => new FakeRegistry().Add(WinScpImporter.SessionsKey);

    private static WinScpImporter Importer(IRegistryKeyReader? registry = null, IImportFiles? files = null,
        Func<string, string?>? env = null) =>
        new(registry ?? new FakeRegistry(), files ?? new FakeImportFiles(), env ?? (_ => null));

    private static ImportListing FromIni(string ini, Func<string, string?>? env = null) =>
        Importer(files: new FakeImportFiles().Add(IniPath, ini), env: env).ListIniAsync(IniPath, CancellationToken.None).GetAwaiter().GetResult();

    [Fact]
    public void ListRegistry_ReadsAnSftpSite()
    {
        var registry = Registry().Add(Key("Prod%20NAS"),
            ("HostName", "nas.example.test"), ("PortNumber", 2222), ("UserName", "alice"),
            ("PublicKeyFile", @"C:\keys\nas.ppk"), ("FSProtocol", 2), ("RemoteDirectory", "/srv/data"));

        var site = Assert.Single(Importer(registry).ListRegistry().Connections);

        Assert.True(site.IsUsable);
        Assert.Equal(ImportSource.WinScp, site.Source);
        Assert.Equal("Prod NAS", site.Label);
        Assert.Equal("nas.example.test", site.Hostname);
        Assert.Equal(2222, site.Port);
        Assert.Equal("alice", site.User);
        Assert.Equal(@"C:\keys\nas.ppk", site.KeyFilePath);
        Assert.True(site.KeyFileNeedsConversion);
        Assert.Equal("/srv/data", site.RemoteFolder);
        Assert.Empty(site.Notices);
    }

    [Fact]
    public void ListRegistry_TreatsAnAbsentPortAndProtocolAsWinScpsDefaults()
    {
        // WinSCP does not save a value that equals its factory default: port 22, protocol 1 (SFTP).
        var registry = Registry().Add(Key("plain"), ("HostName", "h.example.test"), ("UserName", "bob"), ("PublicKeyFile", @"C:\k\id"));

        var site = Assert.Single(Importer(registry).ListRegistry().Connections);

        Assert.True(site.IsUsable);
        Assert.Equal(22, site.Port);
    }

    [Theory]
    [InlineData(5, "FTP")]
    [InlineData(6, "WebDAV")]
    [InlineData(7, "S3")]
    public void ListRegistry_ListsANonSshProtocolAsUnusable(int protocol, string name)
    {
        var registry = Registry().Add(Key("other"), ("HostName", "h.example.test"), ("FSProtocol", protocol));

        var site = Assert.Single(Importer(registry).ListRegistry().Connections);

        Assert.False(site.IsUsable);
        Assert.Contains(name, site.UnusableReason);
    }

    [Fact]
    public void ListRegistry_ScpOnlyIsUsableWithANotice()
    {
        var registry = Registry().Add(Key("scp"), ("HostName", "h.example.test"), ("FSProtocol", 0), ("PublicKeyFile", @"C:\k\id"));

        var site = Assert.Single(Importer(registry).ListRegistry().Connections);

        Assert.True(site.IsUsable);
        Assert.Contains(site.Notices, n => n.Contains("SCP"));
    }

    [Fact]
    public void ListRegistry_LeavesOutDefaultSettingsWorkspacesAndHiddenSessions()
    {
        var registry = Registry()
            .Add(Key("Default%20Settings"), ("HostName", "t.example.test"))
            .Add(Key("Work%20set"), ("HostName", "w.example.test"), ("IsWorkspace", 1))
            .Add(Key("_!_hidden"), ("HostName", "x.example.test"))
            .Add(Key("real"), ("HostName", "r.example.test"));

        var sites = Importer(registry).ListRegistry().Connections;

        Assert.Equal("real", Assert.Single(sites).Label);
    }

    [Fact]
    public void ListRegistry_ExpandsPercentVariablesInHostUserAndKey_AsWinScpDoes()
    {
        string? Env(string name) => name switch { "USERNAME" => "carol", "KEYDIR" => @"C:\keys", "HOSTPART" => "h.example.test", _ => null };
        var registry = Registry().Add(Key("v"),
            ("HostName", "%25HOSTPART%25"), ("UserName", "%25USERNAME%25"), ("PublicKeyFile", @"%25KEYDIR%25\id"));

        var site = Assert.Single(Importer(registry, env: Env).ListRegistry().Connections);

        Assert.Equal("h.example.test", site.Hostname);
        Assert.Equal("carol", site.User);
        Assert.Equal(@"C:\keys\id", site.KeyFilePath);
    }

    [Fact]
    public void ListRegistry_AnUnexpandedVariableInTheKeyPathIsDroppedByTheValidatorRules()
    {
        var registry = Registry().Add(Key("v"), ("HostName", "h.example.test"), ("PublicKeyFile", @"%25NOPE%25\id"));

        var site = Assert.Single(Importer(registry).ListRegistry().Connections);

        Assert.Null(site.KeyFilePath);
    }

    [Fact]
    public void ListRegistry_SplitsUserAtHostLikeWinScpsSetHostName()
    {
        var registry = Registry().Add(Key("s"), ("HostName", "bob@h.example.test"), ("UserName", "alice"));

        var site = Assert.Single(Importer(registry).ListRegistry().Connections);

        Assert.Equal("h.example.test", site.Hostname);
        Assert.Equal("bob", site.User);
    }

    [Theory]
    [InlineData("~")]
    [InlineData("~/www")]
    public void ListRegistry_LeavesAHomeRelativeStartFolderOut_WithANotice(string directory)
    {
        var registry = Registry().Add(Key("s"), ("HostName", "h.example.test"), ("RemoteDirectory", directory));

        var site = Assert.Single(Importer(registry).ListRegistry().Connections);

        Assert.Null(site.RemoteFolder);
        Assert.Contains(site.Notices, n => n.Contains("home folder"));
    }

    [Fact]
    public void ListRegistry_NoticesAProxyAndATunnel()
    {
        var registry = Registry().Add(Key("s"), ("HostName", "h.example.test"), ("ProxyMethod", 2), ("Tunnel", 1));

        var site = Assert.Single(Importer(registry).ListRegistry().Connections);

        Assert.Contains(site.Notices, n => n.Contains("proxy"));
    }

    [Fact]
    public void ListRegistry_OnlyEverAsksForTheValuesItNeeds_SoNoSavedPasswordIsRead()
    {
        var registry = Registry().Add(Key("s"),
            ("HostName", "h.example.test"), ("Password", "SECRET-ENC"), ("PasswordPlain", "SECRET-PLAIN"), ("Passphrase", "SECRET-PP"));

        var listing = Importer(registry).ListRegistry();

        var allowed = new[] { "HostName", "UserName", "PublicKeyFile", "RemoteDirectory", "PortNumber", "FSProtocol", "IsWorkspace", "ProxyMethod", "Tunnel" };
        Assert.All(registry.RequestedValueNames, name => Assert.Contains(name, allowed));
        Assert.DoesNotContain("SECRET", JsonSerializer.Serialize(listing));
    }

    [Fact]
    public void ListRegistry_AMissingOrUnreadableKeyIsAFailure()
    {
        Assert.False(Importer(new FakeRegistry()).ListRegistry().Succeeded);
        Assert.False(Importer(new FakeRegistry { ThrowOnSubKeys = true }).ListRegistry().Succeeded);
    }

    private const string Ini = """
        [Configuration]
        Interface=0
        [Sessions\Default%20Settings]
        HostName=template.example.test
        [Sessions\Prod%20NAS]
        HostName=nas.example.test
        PortNumber=2222
        UserName=alice
        PublicKeyFile=C%3A%5Ckeys%5Cnas.ppk
        FSProtocol=2
        RemoteDirectory=/srv/data
        PasswordPlain=SECRET-PLAIN
        Password=A35C4C5B
        [Sessions\Team/Build%20box]
        HostName=build.example.test
        UserName=bob
        PublicKeyFile=C:\keys\build
        [Sessions\Team/Build%20box\Extra]
        HostName=ignored.example.test
        [Sessions\Space%20set]
        HostName=w.example.test
        IsWorkspace=1
        """;

    [Fact]
    public void ListIni_ReadsSessionsFromTheSessionsSections()
    {
        var listing = FromIni(Ini);

        Assert.True(listing.Succeeded);
        Assert.Equal(["Prod NAS", "Team/Build box"], listing.Connections.Select(c => c.Label).ToArray());
        var prod = listing.Connections[0];
        Assert.Equal("nas.example.test", prod.Hostname);
        Assert.Equal(2222, prod.Port);
        Assert.Equal("alice", prod.User);
        Assert.Equal(@"C:\keys\nas.ppk", prod.KeyFilePath);
        Assert.True(prod.KeyFileNeedsConversion);
        Assert.Equal("/srv/data", prod.RemoteFolder);
        Assert.Equal(@"C:\keys\build", listing.Connections[1].KeyFilePath);
    }

    [Fact]
    public void ListIni_NeverReturnsASavedPassword()
    {
        Assert.DoesNotContain("SECRET", JsonSerializer.Serialize(FromIni(Ini)));
        Assert.DoesNotContain("A35C4C5B", JsonSerializer.Serialize(FromIni(Ini)));
    }

    [Theory]
    [InlineData("this is not an ini file\njust text")]
    [InlineData("")]
    public void ListIni_AFileThatIsNotAnIniFailsCleanly(string text)
    {
        var listing = FromIni(text);

        Assert.False(listing.Succeeded);
        Assert.Empty(listing.Connections);
    }

    [Fact]
    public void ListIni_AnIniWithoutSessionsIsASuccessWithANotice()
    {
        var listing = FromIni("[Configuration]\nInterface=0\n");

        Assert.True(listing.Succeeded);
        Assert.Empty(listing.Connections);
        Assert.NotEmpty(listing.Notices);
    }

    [Theory]
    [InlineData(ImportFileStatus.NotFound)]
    [InlineData(ImportFileStatus.TooLarge)]
    [InlineData(ImportFileStatus.Unreadable)]
    public async Task ListIni_AFileThatCannotBeReadFailsCleanly(ImportFileStatus status)
    {
        var importer = Importer(files: new FakeImportFiles().AddStatus(IniPath, status));

        var listing = await importer.ListIniAsync(IniPath, CancellationToken.None);

        Assert.False(listing.Succeeded);
    }
}
