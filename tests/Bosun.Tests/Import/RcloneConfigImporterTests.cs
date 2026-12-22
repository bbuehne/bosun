using System.Text.Json;
using Bosun.Import;

namespace Bosun.Tests.Import;

/// <summary><see cref="RcloneConfigImporter"/> (bs-coy8.1) over made-up rclone.conf text.</summary>
public sealed class RcloneConfigImporterTests
{
    private const string Path = @"X:\fake\rclone.conf";

    private static Task<ImportListing> List(string text) =>
        new RcloneConfigImporter(new FakeImportFiles().Add(Path, text)).ListAsync(Path, CancellationToken.None);

    private const string Conf = """
        # a comment
        [nas]
        type = sftp
        host = nas.example.test
        user = alice
        port = 2222
        key_file = C:\keys\nas_ed25519
        pass = SECRET-OBSCURED
        key_pem = SECRET-PEM
        key_file_pass = SECRET-PHRASE

        [bosun-nas]
        type = sftp
        host = nas.example.test
        user = alice
        key_file = C:\keys\nas_ed25519

        [drive]
        type = drive
        client_id = abc

        [plain]
        type = sftp
        host = other.example.test
        user = bob
        """;

    [Fact]
    public async Task List_ReadsSftpRemotes_SkipsOtherTypesAndBosunsOwn()
    {
        var listing = await List(Conf);

        Assert.True(listing.Succeeded);
        Assert.Equal(["nas", "plain"], listing.Connections.Select(c => c.Label).ToArray());
        var nas = listing.Connections[0];
        Assert.True(nas.IsUsable);
        Assert.Equal(ImportSource.Rclone, nas.Source);
        Assert.Equal("nas.example.test", nas.Hostname);
        Assert.Equal(2222, nas.Port);
        Assert.Equal("alice", nas.User);
        Assert.Equal(@"C:\keys\nas_ed25519", nas.KeyFilePath);
        Assert.False(nas.KeyFileNeedsConversion);
        Assert.Empty(nas.Notices);
    }

    [Fact]
    public async Task List_DefaultsThePortTo22_AndNoticesAMissingKey()
    {
        var plain = (await List(Conf)).Connections[1];

        Assert.Equal(22, plain.Port);
        Assert.Null(plain.KeyFilePath);
        Assert.Single(plain.Notices);
    }

    [Fact]
    public async Task List_NeverReturnsAPasswordKeyOrPassphrase()
    {
        var dump = JsonSerializer.Serialize(await List(Conf));

        Assert.DoesNotContain("SECRET", dump);
    }

    [Fact]
    public async Task List_NoticesAnExternalSshProgramAndAgentUse()
    {
        var listing = await List("[a]\ntype = sftp\nhost = h.example.test\nssh = ssh -o Foo=bar\nkey_use_agent = true\n");

        var remote = Assert.Single(listing.Connections);
        Assert.Contains(remote.Notices, n => n.Contains("external ssh"));
        Assert.Contains(remote.Notices, n => n.Contains("ssh-agent"));
    }

    [Theory]
    [InlineData("true")]
    [InlineData("True")]
    [InlineData("TRUE")]
    [InlineData("1")]
    [InlineData("t")]
    [InlineData("T")]
    public async Task List_KeyUseAgentTrueInAnyOfGosSpellingsGivesTheAgentNotice(string value)
    {
        var listing = await List($"[a]\ntype = sftp\nhost = h.example.test\nkey_file = C:\\k\\id\nkey_use_agent = {value}\n");

        Assert.Contains(Assert.Single(listing.Connections).Notices, n => n.Contains("ssh-agent"));
    }

    [Theory]
    [InlineData("false")]
    [InlineData("0")]
    [InlineData("")]
    public async Task List_KeyUseAgentFalseGivesNoAgentNotice(string value)
    {
        var listing = await List($"[a]\ntype = sftp\nhost = h.example.test\nkey_file = C:\\k\\id\nkey_use_agent = {value}\n");

        Assert.Empty(Assert.Single(listing.Connections).Notices);
    }

    [Fact]
    public async Task List_LeavesOutAKeyPathWithAnEnvironmentVariable()
    {
        var listing = await List("[a]\ntype = sftp\nhost = h.example.test\nkey_file = $HOME/.ssh/id\n");

        var remote = Assert.Single(listing.Connections);
        Assert.Null(remote.KeyFilePath);
        Assert.Contains(remote.Notices, n => n.Contains("environment variable"));
    }

    [Fact]
    public async Task List_PassesALeadingTildeThrough()
    {
        var listing = await List("[a]\ntype = sftp\nhost = h.example.test\nkey_file = ~/.ssh/id_ed25519\n");

        Assert.Equal("~/.ssh/id_ed25519", Assert.Single(listing.Connections).KeyFilePath);
    }

    [Fact]
    public async Task List_AcceptsRclonesColonSeparatorAndBacktickQuotes()
    {
        var listing = await List("[a]\ntype: sftp\nhost: `h.example.test`\n");

        Assert.Equal("h.example.test", Assert.Single(listing.Connections).Hostname);
    }

    [Theory]
    [InlineData("[a]\ntype = sftp\n")]                                  // no host
    [InlineData("[a]\ntype = sftp\nhost = bad host\n")]                 // invalid host
    [InlineData("[a]\ntype = sftp\nhost = h.example.test\nport = x\n")] // bad port
    [InlineData("[a]\ntype = sftp\nhost = h.example.test\nport = 99999\n")]
    public async Task List_AnUnusableRemoteIsListedWithAReason(string text)
    {
        var remote = Assert.Single((await List(text)).Connections);

        Assert.False(remote.IsUsable);
        Assert.False(string.IsNullOrEmpty(remote.UnusableReason));
    }

    [Theory]
    [InlineData("# Encrypted rclone configuration File\n\nRCLONE_ENCRYPT_V0:\nU0VDUkVU\n")]
    [InlineData("RCLONE_ENCRYPT_V0:\nU0VDUkVU")]
    [InlineData("\uFEFF;note\n  RCLONE_ENCRYPT_V0:  \nxx")]
    public async Task List_AnEncryptedConfigFailsCleanly(string text)
    {
        var listing = await List(text);

        Assert.False(listing.Succeeded);
        Assert.Contains("does not ask for its password", listing.Failure);
        Assert.Empty(listing.Connections);
    }

    [Fact]
    public async Task List_OnlyTheFirstLineDecidesWhetherTheFileIsEncrypted()
    {
        var listing = await List("[a]\ntype = sftp\nhost = h.example.test\n# RCLONE_ENCRYPT_V0:\nRCLONE_ENCRYPT_V0:\n");

        Assert.True(listing.Succeeded);
        Assert.Single(listing.Connections);
    }

    [Fact]
    public async Task List_AnUnknownEncryptionVersionFailsCleanly()
    {
        var listing = await List("RCLONE_ENCRYPT_V7:\nxx");

        Assert.False(listing.Succeeded);
        Assert.Contains("does not know", listing.Failure);
    }

    [Theory]
    [InlineData("just words\nno sections here")]
    [InlineData("")]
    public async Task List_AFileWithNoSectionsFailsCleanly(string text) => Assert.False((await List(text)).Succeeded);

    [Fact]
    public async Task List_AConfigWithNoSftpRemotesIsASuccessWithANotice()
    {
        var listing = await List("[d]\ntype = drive\n");

        Assert.True(listing.Succeeded);
        Assert.Empty(listing.Connections);
        Assert.NotEmpty(listing.Notices);
    }

    [Theory]
    [InlineData(ImportFileStatus.NotFound)]
    [InlineData(ImportFileStatus.TooLarge)]
    [InlineData(ImportFileStatus.Unreadable)]
    public async Task List_AFileThatCannotBeReadFailsCleanly(ImportFileStatus status)
    {
        var importer = new RcloneConfigImporter(new FakeImportFiles().AddStatus(Path, status));

        Assert.False((await importer.ListAsync(Path, CancellationToken.None)).Succeeded);
    }
}
