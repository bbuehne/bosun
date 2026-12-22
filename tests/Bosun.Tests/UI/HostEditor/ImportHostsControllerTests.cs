using Bosun.Configuration;
using Bosun.Import;
using Bosun.Tests.Import;
using Bosun.Tests.UI.HostEditor.Fakes;
using Bosun.UI.HostEditor;

namespace Bosun.Tests.UI.HostEditor;

/// <summary>
/// <see cref="ImportHostsController"/> (bs-coy8.3): which source is read from where, what can be picked,
/// what runs after the pick, and what happens to a PuTTY key. Fakes for the file system, registry, ssh,
/// the key converter, the machine and the configuration: no test here touches a real file, key, drive
/// or process.
/// </summary>
public sealed class ImportHostsControllerTests
{
    private const string FileZillaPath = ImportRig.AppData + @"\FileZilla\sitemanager.xml";
    private const string SshConfigPath = ImportRig.Home + @"\.ssh\config";
    private const string WinScpIni = ImportRig.AppData + @"\WinSCP.ini";

    private static readonly CancellationToken None = CancellationToken.None;

    private static string PuttyKey(string name) => PuttyRegistryImporter.SessionsKey + "\\" + name;

    private static ImportRig WithPuttySession(
        string name = "nas", string host = "nas.example.test", string user = "alice", int port = 22, string? key = @"C:\keys\nas.ppk")
    {
        var rig = new ImportRig();
        rig.Registry.Add(PuttyRegistryImporter.SessionsKey);
        var values = new List<(string, object)> { ("HostName", host), ("Protocol", "ssh"), ("UserName", user), ("PortNumber", port) };
        if (key is not null)
        {
            values.Add(("PublicKeyFile", key));
        }

        rig.Registry.Add(PuttyKey(name), values.ToArray());
        return rig;
    }

    private static async Task<ImportEntry> OnlyEntry(ImportRig rig, ImportSource source = ImportSource.Putty)
    {
        var listing = await rig.Controller.LoadAsync(source, null, None);
        Assert.True(listing.Succeeded, listing.Message);
        return Assert.Single(listing.Entries);
    }

    // ---- reading a source -----------------------------------------------------------------------------

    [Fact]
    public void ConstructingTheController_ReadsNothing()
    {
        var rig = new ImportRig();
        _ = rig.Controller;

        Assert.Empty(rig.Files.Touched);
        Assert.Empty(rig.Registry.RequestedValueNames);
        Assert.Empty(rig.Dumper.Requested);
        Assert.Empty(rig.BitviseReads);
    }

    [Fact]
    public async Task LoadingOneSource_ReadsOnlyThatSource()
    {
        var rig = new ImportRig();
        rig.Files.Add(FileZillaPath, "<FileZilla3><Servers /></FileZilla3>");

        await rig.Controller.LoadAsync(ImportSource.FileZilla, null, None);

        Assert.Equal([FileZillaPath], rig.Files.Touched);
        Assert.Empty(rig.Registry.RequestedValueNames);
        Assert.Empty(rig.Dumper.Requested);
    }

    [Fact]
    public async Task FileZilla_IsReadFromTheStandardPlace_AndRowsCarryNameHostUserPort()
    {
        var rig = new ImportRig();
        rig.Files.Add(FileZillaPath,
            "<FileZilla3><Servers><Server><Host>nas.example.test</Host><Port>2222</Port><Protocol>1</Protocol>"
            + "<Logontype>5</Logontype><User>alice</User><Keyfile>C:\\keys\\id</Keyfile><Name>NAS</Name></Server></Servers></FileZilla3>");

        var entry = await OnlyEntry(rig, ImportSource.FileZilla);

        Assert.Equal("NAS", entry.Name);
        Assert.Equal("nas.example.test", entry.Host);
        Assert.Equal("alice", entry.User);
        Assert.Equal("2222", entry.Port);
        Assert.True(entry.IsSelectable);
    }

    [Fact]
    public async Task ASourceThatIsNotThere_SaysSo_AndNamesThePlaceItLookedIn()
    {
        var rig = new ImportRig();

        var listing = await rig.Controller.LoadAsync(ImportSource.FileZilla, null, None);

        Assert.False(listing.Succeeded);
        Assert.Empty(listing.Entries);
        Assert.Contains("was not found", listing.Message);
        Assert.EndsWith("Looked in: " + FileZillaPath, listing.Message);
    }

    [Fact]
    public async Task AFileTheUserChose_IsReadInsteadOfTheStandardPlace()
    {
        var rig = new ImportRig();
        const string chosen = @"X:\elsewhere\sites.xml";
        rig.Files.Add(chosen, "<FileZilla3><Servers /></FileZilla3>");

        var listing = await rig.Controller.LoadAsync(ImportSource.FileZilla, chosen, None);

        Assert.True(listing.Succeeded);
        Assert.Equal([chosen], rig.Files.Touched);
        Assert.Equal("No connections were found.", listing.Message);
    }

    [Fact]
    public async Task Putty_IsReadFromItsRegistryKey_AndAMissingKeyNamesIt()
    {
        var missing = await new ImportRig().Controller.LoadAsync(ImportSource.Putty, null, None);
        Assert.False(missing.Succeeded);
        Assert.Contains(@"HKEY_CURRENT_USER\" + PuttyRegistryImporter.SessionsKey, missing.Message);

        var entry = await OnlyEntry(WithPuttySession(), ImportSource.Putty);
        Assert.Equal("nas", entry.Name);
        Assert.Equal("nas.example.test", entry.Host);
    }

    [Fact]
    public async Task WinScp_UsesTheRegistry_AndDoesNotOpenTheIniFile()
    {
        var rig = new ImportRig();
        rig.Registry.Add(WinScpImporter.SessionsKey);
        rig.Registry.Add(WinScpImporter.SessionsKey + "\\site1", ("HostName", "nas.example.test"), ("UserName", "alice"), ("PublicKeyFile", @"C:\k\id"));

        var entry = await OnlyEntry(rig, ImportSource.WinScp);

        Assert.Equal("nas.example.test", entry.Host);
        Assert.Empty(rig.Files.Touched);
    }

    [Fact]
    public async Task WinScp_FallsBackToTheIniFile_WhenThereIsNoRegistryKey()
    {
        var rig = new ImportRig();
        rig.Files.Add(WinScpIni, "[Sessions\\site1]\nHostName=ini.example.test\nUserName=bob\nPublicKeyFile=C:\\k\\id\n");

        var entry = await OnlyEntry(rig, ImportSource.WinScp);

        Assert.Equal("ini.example.test", entry.Host);
        Assert.Contains(WinScpIni, rig.Files.Touched);
    }

    [Fact]
    public async Task WinScp_WithNeitherRegistryNorIni_NamesBothPlaces()
    {
        var listing = await new ImportRig().Controller.LoadAsync(ImportSource.WinScp, null, None);

        Assert.False(listing.Succeeded);
        Assert.Contains(@"HKEY_CURRENT_USER\" + WinScpImporter.SessionsKey, listing.Message);
        Assert.Contains(WinScpIni, listing.Message);
    }

    [Fact]
    public async Task Rclone_IsReadFromBosunsConfiguredPath()
    {
        var rig = new ImportRig();
        rig.Files.Add(ImportRig.RclonePath, "[nas]\ntype = sftp\nhost = nas.example.test\nuser = alice\nkey_file = C:\\keys\\id\n");

        var entry = await OnlyEntry(rig, ImportSource.Rclone);

        Assert.Equal("nas", entry.Name);
        Assert.Equal([ImportRig.RclonePath], rig.Files.Touched);

        var missing = await new ImportRig().Controller.LoadAsync(ImportSource.Rclone, null, None);
        Assert.EndsWith("Looked in: " + ImportRig.RclonePath, missing.Message);
    }

    [Fact]
    public async Task OpenSsh_ListsNamesOnly_AndRunsNothing()
    {
        var rig = new ImportRig { Dumper = new FakeSshDumper(_ => SshDumpResult.Ok(ImportRig.Dump())) };
        rig.Files.Add(SshConfigPath, "Host nas\n  HostName nas.example.test\nHost web1 web2\nHost *\n");

        var listing = await rig.Controller.LoadAsync(ImportSource.OpenSshConfig, null, None);

        Assert.True(listing.Succeeded);
        Assert.Equal(["nas", "web1", "web2"], listing.Entries.Select(e => e.Name).ToArray());
        Assert.All(listing.Entries, e =>
        {
            Assert.True(e.IsSelectable);
            Assert.Equal(string.Empty, e.Host);
            Assert.Equal(ImportTexts.DetailsReadOnImport, e.Note);
        });
        // The point of the two steps: listing runs ssh for no name, because a Match exec rule runs a command.
        Assert.Empty(rig.Dumper.Requested);
    }

    [Fact]
    public async Task OpenSsh_WithNoConfigFile_NamesTheFile()
    {
        var listing = await new ImportRig().Controller.LoadAsync(ImportSource.OpenSshConfig, null, None);

        Assert.False(listing.Succeeded);
        Assert.EndsWith("Looked in: " + SshConfigPath, listing.Message);
    }

    [Fact]
    public async Task OpenSsh_ANameSshWouldReadAsAnOption_IsShownButCannotBePicked()
    {
        var rig = new ImportRig();
        rig.Files.Add(SshConfigPath, "Host -oProxyCommand=calc ok\n");

        var listing = await rig.Controller.LoadAsync(ImportSource.OpenSshConfig, null, None);

        var bad = Assert.Single(listing.Entries, e => e.Name.StartsWith('-'));
        Assert.False(bad.IsSelectable);
        Assert.Null(bad.SshName);
        Assert.NotEmpty(bad.Note);
        Assert.True(Assert.Single(listing.Entries, e => e.Name == "ok").IsSelectable);
    }

    [Fact]
    public async Task Bitvise_NeedsAFile_ThenShowsOneRow_WithPortAndKeyNotices()
    {
        var rig = new ImportRig();
        const string file = @"X:\profiles\Home Server.bscp";
        rig.BitviseFiles[file] = [1, 2, 3];

        var none = await rig.Controller.LoadAsync(ImportSource.Bitvise, null, None);
        Assert.False(none.Succeeded);
        Assert.Empty(rig.BitviseReads);

        var listing = await rig.Controller.LoadAsync(ImportSource.Bitvise, file, None);

        Assert.Equal([file], rig.BitviseReads);
        var entry = Assert.Single(listing.Entries);
        Assert.Equal("Home Server", entry.Name);
        Assert.Equal("bitvise.example.test", entry.Host);
        Assert.Equal("carol", entry.User);
        Assert.Equal("22", entry.Port);
        Assert.Contains(ImportTexts.BitvisePort, entry.Connection!.Notices);
        Assert.Contains(ImportTexts.BitviseKey, entry.Connection.Notices);
    }

    [Fact]
    public async Task Bitvise_AProfileThatCannotBeUsed_IsAFailureMessage()
    {
        var rig = new ImportRig { BitviseParser = new FakeBitviseParser(_ => BitviseImportResult.Failed("No host name in it.")) };
        rig.BitviseFiles[@"X:\p.bscp"] = [1];

        var listing = await rig.Controller.LoadAsync(ImportSource.Bitvise, @"X:\p.bscp", None);

        Assert.False(listing.Succeeded);
        Assert.Equal("No host name in it.", listing.Message);
    }

    [Fact]
    public async Task AConnectionThatCannotBeUsed_IsShownWithItsReason_AndCannotBePicked()
    {
        var rig = new ImportRig();
        rig.Registry.Add(PuttyRegistryImporter.SessionsKey);
        rig.Registry.Add(PuttyKey("serial-line"), ("HostName", "COM1"), ("Protocol", "serial"));
        rig.Registry.Add(PuttyKey("good"), ("HostName", "good.example.test"), ("Protocol", "ssh"), ("UserName", "u"));

        var listing = await rig.Controller.LoadAsync(ImportSource.Putty, null, None);

        Assert.Equal(2, listing.Entries.Count);
        var unusable = Assert.Single(listing.Entries, e => e.Name == "serial-line");
        Assert.False(unusable.IsSelectable);
        Assert.NotEmpty(unusable.Note);
        Assert.True(Assert.Single(listing.Entries, e => e.Name == "good").IsSelectable);
        Assert.Contains("1 cannot be imported", listing.Message);
    }

    [Fact]
    public async Task AnImporterThatCannotReadItsSource_NeverEscapesAsAnException()
    {
        var rig = new ImportRig();
        rig.Registry.ThrowOnSubKeys = true;

        var listing = await rig.Controller.LoadAsync(ImportSource.Putty, null, None);

        Assert.False(listing.Succeeded);
        Assert.Contains("could not be read", listing.Message);
    }

    [Fact]
    public async Task ACancelledToken_StopsTheRead_WithoutReadingAnything()
    {
        var rig = new ImportRig();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Controller.LoadAsync(ImportSource.FileZilla, null, cancelled.Token));

        Assert.Empty(rig.Files.Touched);
    }

    // ---- marking a connection that is already added ----------------------------------------------------

    [Theory]
    [InlineData("NAS.Example.Test", "alice", 22, true)]   // host name compares without regard to case
    [InlineData("nas.example.test", "alice", 22, true)]
    [InlineData("nas.example.test", "Alice", 22, false)]  // a user name does not
    [InlineData("nas.example.test", "alice", 2222, false)]
    [InlineData("other.example.test", "alice", 22, false)]
    public async Task AConnectionWithTheSameHostUserAndPort_IsMarked_ButStillPickable(string host, string user, int port, bool marked)
    {
        var rig = WithPuttySession(host: "nas.example.test", user: "alice", port: 22, key: null)
            .WithHosts(ImportRig.Host("existing", host, user, port));

        var entry = await OnlyEntry(rig);

        Assert.True(entry.IsSelectable);
        Assert.Equal(marked ? "EXISTING" : null, entry.AlreadyAddedAs);
        Assert.Equal(marked, entry.Note.Contains("Already added as 'EXISTING'"));
    }

    [Fact]
    public async Task AConnectionWithNoUser_IsNeverMarkedAsAlreadyAdded()
    {
        var rig = new ImportRig();
        rig.Registry.Add(PuttyRegistryImporter.SessionsKey);
        rig.Registry.Add(PuttyKey("nouser"), ("HostName", "nas.example.test"), ("Protocol", "ssh"));
        rig.WithHosts(ImportRig.Host("existing", "nas.example.test", "alice"));

        Assert.Null((await OnlyEntry(rig)).AlreadyAddedAs);
    }

    // ---- importing the picked row ----------------------------------------------------------------------

    [Fact]
    public async Task ARowThatCannotBeImported_IsRefused_BeforeAnythingRuns()
    {
        var rig = new ImportRig { Dumper = new FakeSshDumper(_ => SshDumpResult.Ok(ImportRig.Dump())) };
        var prompts = new ScriptedPrompts();
        var unusable = new ImportEntry
        {
            Source = ImportSource.OpenSshConfig, Name = "-bad", Note = "Its name cannot be passed to ssh safely.",
            IsSelectable = false, SshName = "-bad",
        };

        var outcome = await rig.Controller.ImportAsync(unusable, prompts, None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("Its name cannot be passed to ssh safely.", outcome.Failure);
        Assert.Empty(rig.Dumper.Requested);
        Assert.Empty(prompts.Offers);
    }

    [Fact]
    public async Task OpenSsh_RunsSshOnlyAfterThePick_AndOnlyForThePickedName()
    {
        var rig = new ImportRig { Dumper = new FakeSshDumper(_ => SshDumpResult.Ok(ImportRig.Dump(identityFile: @"C:\keys\id"))) };
        rig.Files.Add(SshConfigPath, "Host first\nHost second\nHost third\n");
        var listing = await rig.Controller.LoadAsync(ImportSource.OpenSshConfig, null, None);
        Assert.Empty(rig.Dumper.Requested);

        var outcome = await rig.Controller.ImportAsync(listing.Entries[1], new ScriptedPrompts(), None);

        Assert.Equal(["second"], rig.Dumper.Requested);
        Assert.True(outcome.Succeeded);
        Assert.Equal("nas.example.test", outcome.Connection!.Hostname);
        Assert.Equal("alice", outcome.Connection.User);
        Assert.Equal(@"C:\keys\id", outcome.Connection.KeyFilePath);
    }

    [Fact]
    public async Task OpenSsh_WhenSshCannotDescribeTheName_NothingIsImported()
    {
        var rig = new ImportRig { Dumper = new FakeSshDumper(_ => SshDumpResult.Failed("ssh -G failed (exit code 255).")) };
        rig.Files.Add(SshConfigPath, "Host only\n");
        var listing = await rig.Controller.LoadAsync(ImportSource.OpenSshConfig, null, None);

        var outcome = await rig.Controller.ImportAsync(listing.Entries[0], new ScriptedPrompts(), None);

        Assert.False(outcome.Succeeded);
        Assert.Contains("ssh -G failed", outcome.Failure);
    }

    [Theory]
    [InlineData("winuser", true)]
    [InlineData("WINUSER", true)]
    [InlineData("alice", false)]
    public async Task OpenSsh_AUserThatIsTheWindowsAccountName_GetsAGuessNotice(string user, bool expectNotice)
    {
        var rig = new ImportRig { Dumper = new FakeSshDumper(_ => SshDumpResult.Ok(ImportRig.Dump(user: user))) };
        rig.Files.Add(SshConfigPath, "Host only\n");
        var listing = await rig.Controller.LoadAsync(ImportSource.OpenSshConfig, null, None);

        var outcome = await rig.Controller.ImportAsync(listing.Entries[0], new ScriptedPrompts(), None);

        var notice = outcome.Connection!.Notices.FirstOrDefault(n => n.Contains("may be a guess"));
        Assert.Equal(expectNotice, notice is not null);
        if (expectNotice)
        {
            Assert.Contains("Windows account name", notice);
            Assert.Contains("Windows account name", outcome.FormNotice);
        }

        // The user stays filled in: the notice is for the person to check it, not a removal.
        Assert.Equal(user, outcome.Connection.User);
    }

    [Fact]
    public async Task TheWindowsAccountNameNotice_IsOnlyForTheOpenSshSource()
    {
        var rig = WithPuttySession(user: ImportRig.WindowsUser, key: null);

        var outcome = await rig.Controller.ImportAsync(await OnlyEntry(rig), new ScriptedPrompts(), None);

        Assert.DoesNotContain(outcome.Connection!.Notices, n => n.Contains("guess"));
    }

    [Fact]
    public async Task AnAlreadyAddedConnection_StillImports_WithANotice()
    {
        var rig = WithPuttySession(key: null).WithHosts(ImportRig.Host("existing", "nas.example.test", "alice"));

        var outcome = await rig.Controller.ImportAsync(await OnlyEntry(rig), new ScriptedPrompts(), None);

        Assert.True(outcome.Succeeded);
        Assert.Contains(outcome.Connection!.Notices, n => n.Contains("already added as 'EXISTING'"));
    }

    [Fact]
    public async Task TheShortName_IsDerivedFromTheLabel_AndTheFormNoticeNamesTheSourceAndEachNotice()
    {
        var rig = WithPuttySession(name: "My%20Server", key: null);

        var outcome = await rig.Controller.ImportAsync(await OnlyEntry(rig), new ScriptedPrompts(), None);

        Assert.Equal("my-server", outcome.SuggestedShortName);
        Assert.StartsWith("Imported from PuTTY: 'My Server'.", outcome.FormNotice);
        Assert.Contains("Nothing is saved until you do.", outcome.FormNotice);
        foreach (var notice in outcome.Connection!.Notices)
        {
            Assert.Contains("- " + notice, outcome.FormNotice);
        }
    }

    [Fact]
    public async Task AKeyThatIsNotAPpk_IsPassedThrough_WithoutBeingLookedAt()
    {
        var rig = WithPuttySession(key: @"C:\keys\id_ed25519");
        var prompts = new ScriptedPrompts();

        var outcome = await rig.Controller.ImportAsync(await OnlyEntry(rig), prompts, None);

        Assert.Equal(@"C:\keys\id_ed25519", outcome.Connection!.KeyFilePath);
        Assert.Empty(rig.Ppk.Inspected);
        Assert.Empty(prompts.Offers);
        Assert.Null(outcome.KeyFileWritten);
    }

    [Fact]
    public void TheController_HasNoWayToSaveAHost()
    {
        // ADR-019 decision 4: import fills a form and the user saves. The controller holds nothing that can write
        // hosts.toml, so no step of the flow can save; the form's own Save is the only writer.
        var types = new[] { typeof(ImportHostsController), typeof(ImportServices), typeof(ImportEnvironment) };
        const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic;
        foreach (var type in types)
        {
            Assert.DoesNotContain(type.GetFields(all), f => typeof(IHostConfigWriter).IsAssignableFrom(f.FieldType));
            Assert.DoesNotContain(type.GetProperties(all), p => typeof(IHostConfigWriter).IsAssignableFrom(p.PropertyType));
        }

        Assert.DoesNotContain(
            typeof(ImportHostsController).GetConstructors().SelectMany(c => c.GetParameters()),
            p => typeof(IHostConfigWriter).IsAssignableFrom(p.ParameterType));
        Assert.DoesNotContain(
            typeof(IImportPrompts).GetMethods().SelectMany(m => m.GetParameters()),
            p => typeof(IHostConfigWriter).IsAssignableFrom(p.ParameterType));
    }

    // ---- a PuTTY key -----------------------------------------------------------------------------------

    private const string Ppk = @"C:\keys\nas.ppk";

    private static ImportRig PpkRig()
    {
        var rig = WithPuttySession(key: Ppk);
        rig.Existing.Add(@"C:\keys");
        rig.Existing.Add(Ppk);
        return rig;
    }

    [Fact]
    public async Task APpkKey_IsOffered_WithTheSuggestedPlace_AndNothingIsWrittenBeforeTheAnswer()
    {
        var rig = PpkRig();
        var prompts = new ScriptedPrompts { Accept = false };

        await rig.Controller.ImportAsync(await OnlyEntry(rig), prompts, None);

        var offer = Assert.Single(prompts.Offers);
        Assert.Equal("nas.ppk", offer.KeyFileName);
        Assert.Equal(@"C:\keys\nas", offer.SuggestedPath);
        Assert.Contains(@"C:\keys\nas", offer.Message);
        Assert.Contains("new copy", offer.Message);
        Assert.Contains("no passphrase", offer.Message);
        Assert.Contains("only this Windows account can read it", offer.Message);
        Assert.Contains("The .ppk file is not changed", offer.Message);
        Assert.Contains("Nothing is written until you have chosen a place", offer.Message);
        Assert.Empty(rig.Ppk.Imported);
        Assert.Empty(rig.FoldersEnsured);
    }

    [Fact]
    public async Task APpkKey_WhenTheUserAccepts_IsConverted_AndTheNewFileBecomesTheKey()
    {
        var rig = PpkRig();
        var prompts = new ScriptedPrompts();
        prompts.Destinations.Enqueue(@"C:\keys\nas");

        var outcome = await rig.Controller.ImportAsync(await OnlyEntry(rig), prompts, None);

        Assert.Equal([(Ppk, @"C:\keys\nas")], rig.Ppk.Imported);
        Assert.Equal(@"C:\keys\nas", outcome.Connection!.KeyFilePath);
        Assert.False(outcome.Connection.KeyFileNeedsConversion);
        Assert.Equal(@"C:\keys\nas", outcome.KeyFileWritten);
        Assert.Contains(outcome.Connection.Notices, n => n.StartsWith("The key was converted.") && n.Contains(@"C:\keys\nas"));
        Assert.Equal(1, prompts.WriteStarted);
        Assert.Equal(1, prompts.WriteFinished);
        Assert.Empty(rig.FoldersEnsured); // the folder was already there
    }

    [Fact]
    public async Task APpkKey_TheUserRefuses_LeavesTheKeyBlank_AndSaysWhy()
    {
        var rig = PpkRig();
        var prompts = new ScriptedPrompts { Accept = false };

        var outcome = await rig.Controller.ImportAsync(await OnlyEntry(rig), prompts, None);

        Assert.Null(outcome.Connection!.KeyFilePath);
        Assert.False(outcome.Connection.KeyFileNeedsConversion);
        Assert.Null(outcome.KeyFileWritten);
        Assert.Empty(rig.Ppk.Imported);
        Assert.Empty(prompts.DestinationSuggestions);
        Assert.Contains("was not converted", outcome.FormNotice);
        Assert.Contains("key file field is empty", outcome.FormNotice);
    }

    [Fact]
    public async Task APpkKey_TheUserCancelsTheSaveDialog_LeavesTheKeyBlank_AndSaysWhy()
    {
        var rig = PpkRig();
        var prompts = new ScriptedPrompts();
        prompts.Destinations.Enqueue(null);

        var outcome = await rig.Controller.ImportAsync(await OnlyEntry(rig), prompts, None);

        Assert.Null(outcome.Connection!.KeyFilePath);
        Assert.Empty(rig.Ppk.Imported);
        Assert.Equal(0, prompts.WriteStarted);
        Assert.Contains("No place was chosen", outcome.FormNotice);
    }

    [Fact]
    public async Task AProtectedKey_IsNotOffered_AndTheNoticeSaysItIsProtectedAndWhatThatMeans()
    {
        var rig = PpkRig();
        rig.Ppk.InspectResult = new PpkImportResult { Status = PpkImportStatus.Protected, Message = "protected" };
        var prompts = new ScriptedPrompts();

        var outcome = await rig.Controller.ImportAsync(await OnlyEntry(rig), prompts, None);

        Assert.Empty(prompts.Offers);
        Assert.Null(outcome.Connection!.KeyFilePath);
        var notice = Assert.Single(outcome.Connection.Notices, n => n.Contains("passphrase"));
        Assert.Contains("is protected by a passphrase", notice);
        Assert.Contains("cannot convert a protected key yet", notice);
        Assert.Contains("a protected key cannot mount a drive today", notice);
        Assert.Empty(rig.Ppk.Imported);
    }

    [Fact]
    public async Task AKeyThatCannotBeRead_IsNotOffered_AndTheNoticeGivesTheReason()
    {
        var rig = PpkRig();
        rig.Ppk.InspectResult = new PpkImportResult { Status = PpkImportStatus.Malformed, Message = "The file is damaged." };
        var prompts = new ScriptedPrompts();

        var outcome = await rig.Controller.ImportAsync(await OnlyEntry(rig), prompts, None);

        Assert.Empty(prompts.Offers);
        Assert.Null(outcome.Connection!.KeyFilePath);
        Assert.Contains("The file is damaged.", outcome.FormNotice);
    }

    [Fact]
    public async Task AConversionThatFails_LeavesTheKeyBlank_ReleasesTheWindow_AndGivesTheReason()
    {
        var rig = PpkRig();
        rig.Ppk.ImportResult = new PpkImportResult { Status = PpkImportStatus.WriteFailed, Message = "The disk is full." };
        var prompts = new ScriptedPrompts();
        prompts.Destinations.Enqueue(@"C:\keys\nas");

        var outcome = await rig.Controller.ImportAsync(await OnlyEntry(rig), prompts, None);

        Assert.Null(outcome.Connection!.KeyFilePath);
        Assert.Null(outcome.KeyFileWritten);
        Assert.Contains("The disk is full.", outcome.FormNotice);
        Assert.Equal(prompts.WriteStarted, prompts.WriteFinished);
        Assert.Equal(1, prompts.WriteFinished);
    }

    [Fact]
    public async Task APpkOnADriveAHostMounts_IsNotReadAtAll()
    {
        var rig = WithPuttySession(key: @"D:\keys\nas.ppk").WithHosts(ImportRig.Host("nas", "nas.example.test", "alice", drive: "D:"));
        var prompts = new ScriptedPrompts();

        var outcome = await rig.Controller.ImportAsync(await OnlyEntry(rig), prompts, None);

        Assert.Empty(rig.Ppk.Inspected);
        Assert.Empty(prompts.Offers);
        Assert.Null(outcome.Connection!.KeyFilePath);
        Assert.Contains("Drive D: is a drive that one of your hosts mounts", outcome.FormNotice);
    }

    [Fact]
    public async Task APpkOnANetworkDrive_IsNotReadAtAll()
    {
        var rig = WithPuttySession(key: @"N:\keys\nas.ppk");
        rig.NetworkDrives.Add('N');

        var outcome = await rig.Controller.ImportAsync(await OnlyEntry(rig), new ScriptedPrompts(), None);

        Assert.Empty(rig.Ppk.Inspected);
        Assert.Contains("network drive", outcome.FormNotice);
    }

    [Fact]
    public async Task APpkNamedWithoutAFullPath_IsNotLookedFor()
    {
        var rig = WithPuttySession(key: @"keys\nas.ppk");

        var outcome = await rig.Controller.ImportAsync(await OnlyEntry(rig), new ScriptedPrompts(), None);

        Assert.Empty(rig.Ppk.Inspected);
        Assert.Contains("without a full path", outcome.FormNotice);
    }

    [Fact]
    public async Task ADestinationOnADriveAHostMounts_IsRefusedInTheFlow_AndNothingIsWrittenThere()
    {
        var rig = PpkRig().WithHosts(ImportRig.Host("other", "other.example.test", "bob", drive: "K:"));
        var prompts = new ScriptedPrompts();
        prompts.Destinations.Enqueue(@"K:\keys\nas");
        prompts.Destinations.Enqueue(@"C:\keys\nas");

        var outcome = await rig.Controller.ImportAsync(await OnlyEntry(rig), prompts, None);

        var problem = Assert.Single(prompts.Problems);
        Assert.Contains("Drive K: is a drive that one of your hosts mounts", problem);
        Assert.Equal(2, prompts.DestinationSuggestions.Count); // asked again
        Assert.DoesNotContain(rig.Ppk.Imported, i => i.Destination.StartsWith("K:", StringComparison.OrdinalIgnoreCase));
        Assert.Equal([(Ppk, @"C:\keys\nas")], rig.Ppk.Imported);
        Assert.Equal(@"C:\keys\nas", outcome.KeyFileWritten);
    }

    [Theory]
    [InlineData(@"\\server\share\nas")]            // a network path
    [InlineData(@"\\?\C:\keys\nas")]               // a device path
    [InlineData(@"C:\keys\nas$")]                  // a character the key setting cannot hold
    [InlineData(@"C:\keys\existing")]              // a file is already there
    [InlineData(@"nas")]                           // not a full path
    public async Task ADestinationThatBreaksTheRules_IsRefused_AndTheDialogAsksAgain(string badPlace)
    {
        var rig = PpkRig();
        rig.Existing.Add(@"C:\keys\existing");
        var prompts = new ScriptedPrompts();
        prompts.Destinations.Enqueue(badPlace);
        prompts.Destinations.Enqueue(null);

        var outcome = await rig.Controller.ImportAsync(await OnlyEntry(rig), prompts, None);

        Assert.Single(prompts.Problems);
        Assert.Empty(rig.Ppk.Imported);
        Assert.Null(outcome.Connection!.KeyFilePath);
    }

    [Fact]
    public async Task ADestinationOnANetworkDrive_IsRefused()
    {
        var rig = PpkRig();
        rig.NetworkDrives.Add('Z');
        var prompts = new ScriptedPrompts();
        prompts.Destinations.Enqueue(@"Z:\keys\nas");
        prompts.Destinations.Enqueue(null);

        await rig.Controller.ImportAsync(await OnlyEntry(rig), prompts, None);

        Assert.Contains("network drive", Assert.Single(prompts.Problems));
        Assert.Empty(rig.Ppk.Imported);
    }

    [Fact]
    public async Task WhenTheKeyIsInTheSshFolder_TheSuggestedPlaceIsAFolderUnderTheProfile_NotTheSshFolder()
    {
        var sshKey = ImportRig.Home + @"\.ssh\putty.ppk";
        var rig = WithPuttySession(key: sshKey);
        rig.Existing.Add(sshKey);
        var prompts = new ScriptedPrompts { Accept = false };

        await rig.Controller.ImportAsync(await OnlyEntry(rig), prompts, None);

        var offer = Assert.Single(prompts.Offers);
        Assert.Equal(ImportRig.FallbackFolder + @"\putty", offer.SuggestedPath);
        Assert.DoesNotContain(@"\.ssh\", offer.SuggestedPath);
    }

    [Fact]
    public async Task TheFallbackFolder_IsCreatedOnlyAfterTheUserAgrees_AndNotAtAllOtherwise()
    {
        var sshKey = ImportRig.Home + @"\.ssh\putty.ppk";
        var rig = WithPuttySession(key: sshKey);
        rig.Existing.Add(sshKey);
        var declined = new ScriptedPrompts { Accept = false };
        await rig.Controller.ImportAsync(await OnlyEntry(rig), declined, None);
        Assert.Empty(rig.FoldersEnsured);

        var cancelled = new ScriptedPrompts();
        cancelled.Destinations.Enqueue(null);
        await rig.Controller.ImportAsync(await OnlyEntry(rig), cancelled, None);
        Assert.Empty(rig.FoldersEnsured);

        var accepted = new ScriptedPrompts();
        accepted.Destinations.Enqueue(ImportRig.FallbackFolder + @"\putty");
        var outcome = await rig.Controller.ImportAsync(await OnlyEntry(rig), accepted, None);

        Assert.Equal([ImportRig.FallbackFolder], rig.FoldersEnsured);
        Assert.Equal(ImportRig.FallbackFolder + @"\putty", outcome.KeyFileWritten);
    }

    [Fact]
    public async Task AFolderThatCannotBeCreated_StopsTheConversion_WithTheReason()
    {
        var sshKey = ImportRig.Home + @"\.ssh\putty.ppk";
        var rig = WithPuttySession(key: sshKey);
        rig.Existing.Add(sshKey);
        rig.EnsureFolderFailure = "Access is denied.";
        var prompts = new ScriptedPrompts();
        prompts.Destinations.Enqueue(ImportRig.FallbackFolder + @"\putty");

        var outcome = await rig.Controller.ImportAsync(await OnlyEntry(rig), prompts, None);

        Assert.Empty(rig.Ppk.Imported);
        Assert.Null(outcome.Connection!.KeyFilePath);
        Assert.Contains("Access is denied.", outcome.FormNotice);
        Assert.Equal(1, prompts.WriteFinished);
    }

    [Fact]
    public async Task ClosingTheWindowWhileTheKeyIsRead_AsksNothing()
    {
        var rig = PpkRig();
        using var source = new CancellationTokenSource();
        rig.Ppk.OnInspect = source.Cancel;
        var prompts = new ScriptedPrompts();
        var entry = await OnlyEntry(rig);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => rig.Controller.ImportAsync(entry, prompts, source.Token));

        Assert.Empty(prompts.Offers);
    }

    [Fact]
    public async Task ACancelledToken_BeforeTheWrite_WritesNothing()
    {
        var rig = PpkRig();
        using var source = new CancellationTokenSource();
        var prompts = new ScriptedPrompts { OnPickDestination = () => source.Cancel() };
        prompts.Destinations.Enqueue(@"C:\keys\nas");
        var entry = await OnlyEntry(rig);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => rig.Controller.ImportAsync(entry, prompts, source.Token));

        Assert.Empty(rig.Ppk.Imported);
        Assert.Equal(0, prompts.WriteStarted);
    }

    [Fact]
    public async Task OnceTheWriteHasBegun_ACancelledTokenDoesNotStopIt()
    {
        var rig = PpkRig();
        using var source = new CancellationTokenSource();
        var prompts = new ScriptedPrompts();
        prompts.Destinations.Enqueue(@"C:\keys\nas");
        var entry = await OnlyEntry(rig);

        // The token is cancelled the moment the write starts (the window closing). The file is still finished
        // and reported, never left half-made or made without the user being told.
        var outcome = await rig.Controller.ImportAsync(entry, new CancelOnWritePrompts(prompts, source), source.Token);

        Assert.Equal(@"C:\keys\nas", outcome.KeyFileWritten);
        Assert.Single(rig.Ppk.Imported);
    }

    private sealed class CancelOnWritePrompts(ScriptedPrompts inner, CancellationTokenSource source) : IImportPrompts
    {
        public bool OfferKeyConversion(KeyConversionOffer offer) => inner.OfferKeyConversion(offer);

        public string? PickKeyDestination(string? suggestedPath) => inner.PickKeyDestination(suggestedPath);

        public void ShowProblem(string message) => inner.ShowProblem(message);

        public void KeyWriteStarted()
        {
            inner.KeyWriteStarted();
            source.Cancel();
        }

        public void KeyWriteFinished() => inner.KeyWriteFinished();
    }

    // ---- texts and the list of sources -----------------------------------------------------------------

    [Fact]
    public void TheKeyKeptMessage_SaysWhereTheFileIs()
    {
        var text = ImportTexts.KeyKeptMessage(@"C:\keys\nas");

        Assert.Contains(@"C:\keys\nas", text);
        Assert.Contains("No host was added", text);
    }

    [Fact]
    public void NoText_BlamesTheUser()
    {
        var samples = new[]
        {
            ImportTexts.KeyDeclined("a.ppk"), ImportTexts.KeyProtected("a.ppk"), ImportTexts.KeyNoPlaceChosen("a.ppk"),
            ImportTexts.KeyOffer("a.ppk", @"C:\k\a"), ImportTexts.WindowsAccountNameGuess("u"), ImportTexts.SshRunsOnlyForThePickedName,
        };

        foreach (var text in samples)
        {
            Assert.DoesNotContain("you forgot", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("you must have", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("your fault", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("invalid", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void TheSshSentence_IsOneShortSentence()
    {
        Assert.Single(ImportTexts.SshRunsOnlyForThePickedName.Split(". ", StringSplitOptions.RemoveEmptyEntries));
        Assert.True(ImportTexts.SshRunsOnlyForThePickedName.Length < 140);
    }

    [Fact]
    public void TheSourcesAreTheSixTheMaintainerChose_InOrder()
    {
        Assert.Equal(
            ["OpenSSH config", "FileZilla", "PuTTY", "WinSCP", "rclone", "Bitvise"],
            ImportSourceCatalog.All.Select(o => o.Name).ToArray());
        Assert.True(ImportSourceCatalog.For(ImportSource.Bitvise).FileRequired);
        Assert.False(ImportSourceCatalog.For(ImportSource.Putty).CanChooseFile);
        Assert.False(ImportSourceCatalog.For(ImportSource.OpenSshConfig).CanChooseFile);
    }
}
