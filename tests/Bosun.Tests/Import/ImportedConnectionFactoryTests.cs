using Bosun.Import;

namespace Bosun.Tests.Import;

/// <summary><see cref="ImportedConnectionFactory"/> (bs-coy8.1): what an importer hands the form has
/// passed <c>ConfigValidator</c>'s rules for host name, port, user and key path.</summary>
public sealed class ImportedConnectionFactoryTests
{
    private static ImportedConnection Make(
        string? host = "nas.example.test", int? port = null, string? user = "alice", string? key = null,
        string? folder = null, string? label = "My NAS") =>
        ImportedConnectionFactory.Create(ImportSource.Putty, label, host, port, user, key, folder);

    [Fact]
    public void Create_KeepsValidValues_AndDefaultsThePortTo22()
    {
        var result = Make(key: @"C:\keys\id_ed25519", folder: "/srv/data");

        Assert.True(result.IsUsable);
        Assert.Equal("My NAS", result.Label);
        Assert.Equal("nas.example.test", result.Hostname);
        Assert.Equal(22, result.Port);
        Assert.Equal("alice", result.User);
        Assert.Equal(@"C:\keys\id_ed25519", result.KeyFilePath);
        Assert.False(result.KeyFileNeedsConversion);
        Assert.Equal("/srv/data", result.RemoteFolder);
        Assert.Empty(result.Notices);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Create_WithNoHost_IsUnusable(string? host)
    {
        var result = Make(host: host);

        Assert.False(result.IsUsable);
        Assert.Null(result.Hostname);
        Assert.Equal("My NAS", result.Label);
    }

    [Theory]
    [InlineData("-oProxyCommand=calc")]
    [InlineData("host name")]
    [InlineData("host;rm")]
    [InlineData("[::1]")]
    [InlineData("a..b")]
    public void Create_WithAHostNameTheValidatorRejects_IsUnusable(string host)
    {
        var result = Make(host: host);

        Assert.False(result.IsUsable);
        Assert.Null(result.Hostname);
    }

    [Theory]
    [InlineData("192.0.2.10")]
    [InlineData("2001:db8::1")]
    [InlineData("nas")]
    public void Create_AcceptsAddressesAndSingleLabelNames(string host) => Assert.True(Make(host: host).IsUsable);

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(-1)]
    public void Create_WithAPortOutOfRange_IsUnusable(int port) => Assert.False(Make(port: port).IsUsable);

    [Theory]
    [InlineData("bob smith")]
    [InlineData("-bob")]
    [InlineData("a;b")]
    [InlineData(@"DOMAIN\bob")]
    public void Create_DropsAUserNameTheValidatorRejects_WithANotice(string user)
    {
        var result = Make(user: user);

        Assert.True(result.IsUsable);
        Assert.Null(result.User);
        Assert.Single(result.Notices);
    }

    [Theory]
    [InlineData("C:\\keys\\a\"b")]
    [InlineData("C:\\keys\\%USERNAME%\\id")]
    [InlineData("C:\\keys\\a!b")]
    [InlineData("C:\\keys\\dir\\")]
    [InlineData("\\\\server\\share\\id")]
    [InlineData("//server/share/id")]
    [InlineData("\\\\?\\C:\\id")]
    public void Create_DropsAKeyPathTheValidatorRejects_WithANotice(string key)
    {
        var result = Make(key: key);

        Assert.True(result.IsUsable);
        Assert.Null(result.KeyFilePath);
        Assert.Single(result.Notices);
    }

    [Theory]
    [InlineData(@"C:\keys\work.ppk")]
    [InlineData(@"C:\keys\WORK.PPK")]
    public void Create_FlagsAPpkKeyAsNeedingConversion(string key)
    {
        var result = Make(key: key);

        Assert.Equal(key, result.KeyFilePath);
        Assert.True(result.KeyFileNeedsConversion);
    }

    [Fact]
    public void Create_CleansTheLabel_AndFallsBackToTheHost()
    {
        Assert.Equal("ab", Make(label: "a\r\n\u001b[31mb".Replace("[31m", string.Empty)).Label);
        Assert.Equal("nas.example.test", Make(label: "  \t ").Label);
        Assert.Equal(100, Make(label: new string('x', 500)).Label.Length);
    }

    [Fact]
    public void Create_DropsAFolderWithAControlCharacter()
    {
        var result = Make(folder: "/srv\n/data");

        Assert.Null(result.RemoteFolder);
        Assert.Single(result.Notices);
    }

    [Fact]
    public void Unusable_NeverEmitsAnEmptyLabel()
    {
        Assert.Equal("(unnamed)", ImportedConnectionFactory.Unusable(ImportSource.Putty, "\n", "x").Label);
    }
}
