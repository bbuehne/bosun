using Bosun.Import;

namespace Bosun.Tests.Import;

/// <summary><see cref="OpenSshConfigImporter"/> (bs-coy8.1): a fake file system and a fake ssh, so no test
/// reads <c>~/.ssh</c> or starts a process.</summary>
public sealed class OpenSshConfigImporterTests
{
    private const string Home = @"X:\fake\home";
    private const string SshDir = @"X:\fake\home\.ssh";

    private static OpenSshConfigImporter Importer(FakeImportFiles files, FakeSshDumper? dumper = null) =>
        new(files, dumper ?? new FakeSshDumper(_ => SshDumpResult.Failed("not expected")), Home);

    private static FakeImportFiles Config(string text) => new FakeImportFiles().Add(SshDir + @"\config", text);

    private static async Task<SshHostNameListing> Names(FakeImportFiles files) =>
        await Importer(files).ListHostNamesAsync(CancellationToken.None);

    // ---- listing ---------------------------------------------------------------------------------

    [Fact]
    public async Task ListHostNames_ReturnsConcreteNames_AndSkipsPatternsAndNegations()
    {
        var listing = await Names(Config("""
            Host nas
            Host *
            Host *.example.test  dev?
            Host !bad web1 web2
              HostName ignored.example.test
            host = lower
            Host "quoted name"
            """));

        Assert.True(listing.Succeeded);
        Assert.Equal(["nas", "web1", "web2", "lower", "quoted name"], listing.Names.ToArray());
    }

    [Fact]
    public async Task ListHostNames_IgnoresCommentsAndTrailingComments()
    {
        var listing = await Names(Config("# Host hidden\n  Host one # Host two\n\tHost\tthree\n"));

        Assert.Equal(["one", "three"], listing.Names.ToArray());
    }

    [Fact]
    public async Task ListHostNames_DeduplicatesNames()
    {
        Assert.Equal(["a", "b"], (await Names(Config("Host a b\nHost a\n"))).Names.ToArray());
    }

    [Fact]
    public async Task ListHostNames_FollowsIncludes_RelativeToTheSshFolder_WithGlobsInLexicalOrder()
    {
        var files = Config("Host first\nInclude conf.d/*.conf extra\nHost last\n")
            .Add(SshDir + @"\conf.d\20-b.conf", "Host from-b\n")
            .Add(SshDir + @"\conf.d\10-a.conf", "Host from-a\n")
            .Add(SshDir + @"\conf.d\readme.txt", "Host not-included\n")
            .Add(SshDir + @"\conf.d\.hidden.conf", "Host dotfile\n")
            .Add(SshDir + @"\extra", "Host from-extra\n");

        var listing = await Names(files);

        Assert.Equal(["first", "from-a", "from-b", "from-extra", "last"], listing.Names.ToArray());
    }

    [Fact]
    public async Task ListHostNames_ExpandsATildeIncludeAndAcceptsAnAbsoluteOne()
    {
        var files = Config("Include ~/shared/hosts\nInclude Y:\\other\\hosts\n")
            .Add(Home + @"\shared\hosts", "Host tilde\n")
            .Add(@"Y:\other\hosts", "Host absolute\n");

        Assert.Equal(["tilde", "absolute"], (await Names(files)).Names.ToArray());
    }

    [Fact]
    public async Task ListHostNames_StopsAnIncludeCycle()
    {
        var files = Config("Host top\nInclude a\n")
            .Add(SshDir + @"\a", "Host in-a\nInclude b\n")
            .Add(SshDir + @"\b", "Host in-b\nInclude a\nInclude config\n");

        var listing = await Names(files);

        Assert.Equal(["top", "in-a", "in-b"], listing.Names.ToArray());
        Assert.Empty(listing.Notices); // stopped by the cycle check, not by running into the depth limit
    }

    [Fact]
    public async Task ListHostNames_BoundsIncludeDepth()
    {
        var files = Config("Include l1\n");
        for (var i = 1; i <= 30; i++)
        {
            files.Add(SshDir + @"\l" + i, $"Host at-{i}\nInclude l{i + 1}\n");
        }

        var listing = await Names(files);

        Assert.True(listing.Names.Count is > 5 and < 20);
        Assert.Contains(listing.Notices, n => n.Contains("nested too deeply"));
    }

    [Theory]
    [InlineData("Include ${HOME}/x")]
    [InlineData("Include %d/x")]
    [InlineData("Include dir*/file")]
    public async Task ListHostNames_SaysWhenAnIncludeIsNotFollowed(string include)
    {
        var listing = await Names(Config("Host a\n" + include + "\n"));

        Assert.Equal(["a"], listing.Names.ToArray());
        Assert.Single(listing.Notices);
    }

    [Fact]
    public async Task ListHostNames_AMissingIncludeIsIgnored_AsSshDoes()
    {
        var listing = await Names(Config("Include nothing-here\nHost a\n"));

        Assert.Equal(["a"], listing.Names.ToArray());
        Assert.Empty(listing.Notices);
    }

    [Fact]
    public async Task ListHostNames_DoesNotLookAtNetworkIncludePaths()
    {
        var files = Config("Include \\\\server\\share\\hosts\nHost a\n");

        await Names(files);

        Assert.DoesNotContain(files.Touched, p => p.StartsWith("\\\\"));
    }

    [Theory]
    [InlineData(ImportFileStatus.NotFound)]
    [InlineData(ImportFileStatus.TooLarge)]
    [InlineData(ImportFileStatus.Unreadable)]
    public async Task ListHostNames_ATopFileThatCannotBeReadIsAFailure(ImportFileStatus status)
    {
        var listing = await Names(new FakeImportFiles().AddStatus(SshDir + @"\config", status));

        Assert.False(listing.Succeeded);
        Assert.Empty(listing.Names);
    }

    [Fact]
    public async Task ListHostNames_AnEmptyConfigIsASuccessWithANotice()
    {
        var listing = await Names(Config("# nothing\n"));

        Assert.True(listing.Succeeded);
        Assert.NotEmpty(listing.Notices);
    }

    [Fact]
    public async Task ListHostNames_StopsAtTheNameLimit()
    {
        var text = string.Join('\n', Enumerable.Range(0, OpenSshConfigImporter.MaxNames + 10).Select(i => "Host h" + i));

        var listing = await Names(Config(text));

        Assert.Equal(OpenSshConfigImporter.MaxNames, listing.Names.Count);
        Assert.NotEmpty(listing.Notices);
    }

    [Fact]
    public async Task ListHostNames_NeverRunsSsh()
    {
        var dumper = new FakeSshDumper(_ => SshDumpResult.Ok(""));

        await Importer(Config("Host a\nMatch exec \"calc\"\nHost b\n"), dumper).ListHostNamesAsync(CancellationToken.None);

        Assert.Empty(dumper.Requested);
    }

    [Theory]
    [InlineData("a*", true)]
    [InlineData("*.conf", true)]
    [InlineData("10-?.conf", true)]
    [InlineData("*.CONF", true)]
    [InlineData("*.txt", false)]
    [InlineData("*", false)]   // never matches a dot file
    public void WildcardMatches_FollowsFileNameGlobRules(string pattern, bool expected)
    {
        var name = pattern == "*" ? ".hidden" : pattern == "a*" ? "abc" : "10-a.conf";
        Assert.Equal(expected, OpenSshConfigImporter.WildcardMatches(pattern, name));
    }

    // ---- resolving -------------------------------------------------------------------------------

    private static string Dump(
        string host = "nas.example.test", string port = "2222", string user = "alice",
        string[]? identityFiles = null, string extra = "") =>
        "user " + user + "\nhostname " + host + "\nport " + port + "\n"
        + string.Concat((identityFiles ?? [@"X:\keys\nas"]).Select(f => "identityfile " + f + "\n"))
        + "forwardagent no\n" + extra;

    private static Task<ImportedConnection> Resolve(string name, FakeImportFiles files, string dump, FakeSshDumper? dumper = null) =>
        Importer(files, dumper ?? new FakeSshDumper(_ => SshDumpResult.Ok(dump))).ResolveAsync(name, CancellationToken.None);

    [Fact]
    public async Task Resolve_ReadsWhatSshReports()
    {
        var dumper = new FakeSshDumper(_ => SshDumpResult.Ok(Dump()));

        var result = await Resolve("nas", new FakeImportFiles(), "", dumper);

        Assert.Equal(["nas"], dumper.Requested);
        Assert.True(result.IsUsable);
        Assert.Equal(ImportSource.OpenSshConfig, result.Source);
        Assert.Equal("nas", result.Label);
        Assert.Equal("nas.example.test", result.Hostname);
        Assert.Equal(2222, result.Port);
        Assert.Equal("alice", result.User);
        Assert.Equal(@"X:\keys\nas", result.KeyFilePath);
        Assert.Empty(result.Notices);
    }

    [Fact]
    public async Task Resolve_WithNoConfiguredKey_OffersOnlyADefaultKeyThatExists()
    {
        var defaults = new[]
        {
            "~/.ssh/id_rsa", "~/.ssh/id_ecdsa", "~/.ssh/id_ed25519",
        };
        var files = new FakeImportFiles().Add(SshDir + @"\id_ed25519", "key");

        var result = await Resolve("nas", files, Dump(identityFiles: defaults));

        Assert.Equal(SshDir + @"\id_ed25519", result.KeyFilePath);
        Assert.Empty(result.Notices);
    }

    [Fact]
    public async Task Resolve_WithNoDefaultKeyPresent_OffersNoKeyAndSaysSo()
    {
        var result = await Resolve("nas", new FakeImportFiles(), Dump(identityFiles: ["~/.ssh/id_rsa", "~/.ssh/id_ed25519"]));

        Assert.True(result.IsUsable);
        Assert.Null(result.KeyFilePath);
        Assert.Contains(result.Notices, n => n.Contains("No key file was found"));
    }

    [Fact]
    public async Task Resolve_AConfiguredKeyOutsideTheSshFolderIsOfferedWithoutLookingForIt()
    {
        var files = new FakeImportFiles();

        var result = await Resolve("nas", files, Dump(identityFiles: [@"Z:\keys\work", "~/.ssh/id_rsa"]));

        Assert.Equal(@"Z:\keys\work", result.KeyFilePath);
        Assert.DoesNotContain(files.Touched, p => p.StartsWith("Z:"));
    }

    [Fact]
    public async Task Resolve_NeverLooksForOrOffersANetworkKeyPath()
    {
        var files = new FakeImportFiles();

        var result = await Resolve("nas", files, Dump(identityFiles: [@"\\server\share\id", "//server/share/id2"]));

        Assert.Null(result.KeyFilePath);
        Assert.Empty(files.Touched);
    }

    [Fact]
    public async Task Resolve_SkipsANetworkKeyAndOffersTheNextOne()
    {
        var result = await Resolve("nas", new FakeImportFiles(), Dump(identityFiles: [@"\\server\share\id", @"Z:\keys\ok"]));

        Assert.Equal(@"Z:\keys\ok", result.KeyFilePath);
    }

    [Theory]
    [InlineData(@"~\.ssh\id_ed25519")]
    [InlineData("~/.ssh/id_ed25519")]
    public async Task Resolve_ExpandsATildeWithEitherSlash(string identityFile)
    {
        var files = new FakeImportFiles().Add(SshDir + @"\id_ed25519", "key");

        var result = await Resolve("nas", files, Dump(identityFiles: [identityFile]));

        Assert.Equal(SshDir + @"\id_ed25519", result.KeyFilePath);
    }

    [Fact]
    public async Task Resolve_AKeyListedAsNoneIsNotOffered()
    {
        var result = await Resolve("nas", new FakeImportFiles(), Dump(identityFiles: ["none"]));

        Assert.Null(result.KeyFilePath);
    }

    [Theory]
    [InlineData("proxyjump bastion.example.test")]
    [InlineData("proxycommand ssh -W %h:%p bastion")]
    public async Task Resolve_NoticesAJumpHost(string line)
    {
        var result = await Resolve("nas", new FakeImportFiles(), Dump(extra: line + "\n"));

        Assert.True(result.IsUsable);
        Assert.Contains(result.Notices, n => n.Contains("jump host"));
    }

    [Theory]
    [InlineData("proxyjump none")]
    [InlineData("proxycommand none")]
    [InlineData("")]
    public async Task Resolve_NoJumpNoticeWhenThereIsNoJump(string line)
    {
        var result = await Resolve("nas", new FakeImportFiles(), Dump(extra: line + "\n"));

        Assert.DoesNotContain(result.Notices, n => n.Contains("jump host"));
    }

    [Theory]
    [InlineData("-oProxyCommand=calc")]
    [InlineData("-G")]
    [InlineData("user@host")]
    [InlineData("ssh://user@host")]
    [InlineData("ssh://host.example.test")]
    [InlineData("two words")]
    [InlineData("quo\"te")]
    [InlineData("wild*")]
    [InlineData("")]
    [InlineData("new\nline")]
    public async Task Resolve_RefusesANameSshWouldReadAsAnOptionOrAUrl_WithoutRunningSsh(string name)
    {
        var dumper = new FakeSshDumper(_ => SshDumpResult.Ok(Dump()));

        var result = await Importer(new FakeImportFiles(), dumper).ResolveAsync(name, CancellationToken.None);

        Assert.False(result.IsUsable);
        Assert.Empty(dumper.Requested);
    }

    [Fact]
    public async Task Resolve_AnSshFailureIsAnUnusableResult_NotAnException()
    {
        var result = await Resolve("nas", new FakeImportFiles(), "", new FakeSshDumper(_ => SshDumpResult.Failed("ssh.exe was not found")));

        Assert.False(result.IsUsable);
        Assert.Contains("ssh.exe was not found", result.UnusableReason);
    }

    [Fact]
    public async Task Resolve_ADumperThatThrowsIsAnUnusableResult()
    {
        var result = await Importer(new FakeImportFiles(), new FakeSshDumper(_ => throw new InvalidOperationException("boom")))
            .ResolveAsync("nas", CancellationToken.None);

        Assert.False(result.IsUsable);
        Assert.DoesNotContain("boom", result.UnusableReason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("user a\nport 22\n")]                          // no hostname line
    [InlineData("hostname bad host\nport 22\n")]
    [InlineData("hostname h.example.test\nport banana\n")]
    [InlineData("hostname h.example.test\nport 70000\n")]
    [InlineData("hostname -oProxyCommand=x\nport 22\n")]
    public async Task Resolve_UnusableOrHostileOutputIsAnUnusableResult(string dump)
    {
        var result = await Resolve("nas", new FakeImportFiles(), dump);

        Assert.False(result.IsUsable);
    }

    [Fact]
    public async Task Resolve_AUserNameTheValidatorRejectsIsDropped()
    {
        var result = await Resolve("nas", new FakeImportFiles(), Dump(user: "DOMAIN\\alice"));

        Assert.True(result.IsUsable);
        Assert.Null(result.User);
        Assert.NotEmpty(result.Notices);
    }

    [Fact]
    public async Task Resolve_KeyPathWithPpkIsFlagged()
    {
        var result = await Resolve("nas", new FakeImportFiles(), Dump(identityFiles: [@"Z:\keys\work.ppk"]));

        Assert.True(result.KeyFileNeedsConversion);
    }
}
