using System.Text.Json;
using Bosun.Import;

namespace Bosun.Tests.Import;

/// <summary><see cref="PuttyRegistryImporter"/> (bs-coy8.1), against a fake registry.</summary>
public sealed class PuttyRegistryImporterTests
{
    private static string Key(string escapedName) => PuttyRegistryImporter.SessionsKey + "\\" + escapedName;

    private static FakeRegistry Registry() => new FakeRegistry().Add(PuttyRegistryImporter.SessionsKey);

    [Fact]
    public void List_ReadsAnSshSession()
    {
        var registry = Registry().Add(Key("My%20Server"),
            ("HostName", "nas.example.test"), ("Protocol", "ssh"), ("PortNumber", 2222), ("UserName", "alice"),
            ("PublicKeyFile", @"C:\keys\nas.ppk"));

        var listing = new PuttyRegistryImporter(registry).List();

        var session = Assert.Single(listing.Connections);
        Assert.True(session.IsUsable);
        Assert.Equal(ImportSource.Putty, session.Source);
        Assert.Equal("My Server", session.Label);
        Assert.Equal("nas.example.test", session.Hostname);
        Assert.Equal(2222, session.Port);
        Assert.Equal("alice", session.User);
        Assert.Equal(@"C:\keys\nas.ppk", session.KeyFilePath);
        Assert.True(session.KeyFileNeedsConversion);
        Assert.Empty(session.Notices);
    }

    [Fact]
    public void List_LeavesOutDefaultSettings_AndDefaultsThePortTo22()
    {
        var registry = Registry()
            .Add(Key("Default%20Settings"), ("HostName", "template.example.test"), ("Protocol", "ssh"))
            .Add(Key("nas"), ("HostName", "nas.example.test"), ("Protocol", "ssh"));

        var listing = new PuttyRegistryImporter(registry).List();

        var session = Assert.Single(listing.Connections);
        Assert.Equal("nas", session.Label);
        Assert.Equal(22, session.Port);
    }

    [Theory]
    [InlineData("telnet")]
    [InlineData("serial")]
    [InlineData("raw")]
    [InlineData("")]
    public void List_ListsAnotherProtocolAsUnusable(string protocol)
    {
        var registry = Registry().Add(Key("old"), ("HostName", "host.example.test"), ("Protocol", protocol));

        var session = Assert.Single(new PuttyRegistryImporter(registry).List().Connections);

        Assert.False(session.IsUsable);
        Assert.Null(session.Hostname);
    }

    [Fact]
    public void List_ASessionWithNoHostNameIsUnusable()
    {
        var registry = Registry().Add(Key("empty"), ("Protocol", "ssh"), ("HostName", ""));

        var session = Assert.Single(new PuttyRegistryImporter(registry).List().Connections);

        Assert.False(session.IsUsable);
    }

    [Theory]
    [InlineData("bob@host.example.test", "host.example.test", "bob")]
    [InlineData("@host.example.test", "host.example.test", "alice")]
    [InlineData("host.example.test", "host.example.test", "alice")]
    public void List_SplitsUserAtHost_ThePartBeforeTheLastAtSignWins(string hostName, string expectedHost, string expectedUser)
    {
        var registry = Registry().Add(Key("s"), ("HostName", hostName), ("Protocol", "ssh"), ("UserName", "alice"));

        var session = Assert.Single(new PuttyRegistryImporter(registry).List().Connections);

        Assert.Equal(expectedHost, session.Hostname);
        Assert.Equal(expectedUser, session.User);
    }

    [Fact]
    public void List_NoticesAProxy_AndAMissingKey()
    {
        var registry = Registry().Add(Key("s"), ("HostName", "h.example.test"), ("Protocol", "ssh"), ("ProxyMethod", 3));

        var session = Assert.Single(new PuttyRegistryImporter(registry).List().Connections);

        Assert.Equal(2, session.Notices.Count);
    }

    [Fact]
    public void List_DoesNotExpandPercentVariablesInTheKeyPath_SoTheValidatorDropsIt()
    {
        var registry = Registry().Add(Key("s"),
            ("HostName", "h.example.test"), ("Protocol", "ssh"), ("PublicKeyFile", @"%USERPROFILE%\k.ppk"));

        var session = Assert.Single(new PuttyRegistryImporter(registry).List().Connections);

        Assert.Null(session.KeyFilePath);
        Assert.Contains(session.Notices, n => n.Contains("key file path"));
    }

    [Fact]
    public void List_OnlyEverAsksForTheValuesItNeeds()
    {
        var registry = Registry().Add(Key("s"),
            ("HostName", "h.example.test"), ("Protocol", "ssh"), ("ProxyPassword", "SECRET-PROXY"), ("ProxyUsername", "x"));

        var listing = new PuttyRegistryImporter(registry).List();

        var allowed = new[] { "HostName", "Protocol", "PortNumber", "UserName", "PublicKeyFile", "ProxyMethod" };
        Assert.All(registry.RequestedValueNames, name => Assert.Contains(name, allowed));
        Assert.DoesNotContain("SECRET", JsonSerializer.Serialize(listing));
    }

    [Fact]
    public void List_AMissingKeyIsAFailure()
    {
        var listing = new PuttyRegistryImporter(new FakeRegistry()).List();

        Assert.False(listing.Succeeded);
        Assert.Empty(listing.Connections);
    }

    [Fact]
    public void List_AnUnreadableKeyIsAFailure_NotAnException()
    {
        var listing = new PuttyRegistryImporter(new FakeRegistry { ThrowOnSubKeys = true }).List();

        Assert.False(listing.Succeeded);
        Assert.Contains("access denied", listing.Failure);
    }

    [Fact]
    public void List_NoSessionsIsASuccessWithANotice()
    {
        var listing = new PuttyRegistryImporter(Registry()).List();

        Assert.True(listing.Succeeded);
        Assert.Empty(listing.Connections);
        Assert.NotEmpty(listing.Notices);
    }

    [Fact]
    public void List_StopsWhenCancelled()
    {
        var registry = Registry().Add(Key("s"), ("HostName", "h.example.test"), ("Protocol", "ssh"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => new PuttyRegistryImporter(registry).List(cts.Token));
    }
}
