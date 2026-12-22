using Bosun.Configuration;
using Bosun.Hosting;
using Bosun.Tests.Configuration.Fakes;

namespace Bosun.Tests.Configuration;

/// <summary>
/// bs-425x. What the config store and writer do when the file changes in ways the watcher does not (or
/// does not clearly) announce: no event at all, several events for one save, an undo back to text Bosun
/// itself wrote. Plus the single <c>hosts.toml.bak</c> backup every save makes.
/// </summary>
/// <remarks>
/// The store's half is deterministic (a fake watcher and a fake clock, as in the rest of the suite); its
/// reader and the writer share one real temp file, so "what is on disk" means one thing. Nothing here
/// touches a real <c>hosts.toml</c>.
/// </remarks>
public sealed class ConfigFileChangeDetectionTests : IDisposable
{
    private static readonly Func<string, bool> AlwaysExists = _ => true;

    private const string Base = """
        [global]
        rclone_rc_port = 5599

        [hosts.nas]
        display_name  = "NAS"
        hostname      = "nas.example.internal"
        port          = 22
        user          = "someuser"
        identity_file = "~/.ssh/id_ed25519"

          [hosts.nas.mount]
          mode                 = "persistent"
          drive                = "N:"
          remote_path          = "/volume1/share"
          vfs_cache_mode       = "writes"
          network_mode         = true
          idle_unmount_seconds = 0

          [hosts.nas.session]
          autostart    = false
          reconnect    = true
          tmux         = false
          tab_color    = "#2D5F3F"
          color_scheme = "Campbell"

          [hosts.nas.probe]
          interval_seconds = 60
          deep_probe       = true
        """;

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "bosun-tests", "config-change-detection", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static HostConfig NewHost(string key = "added", string drive = "P:") => new()
    {
        Key = key,
        DisplayName = "Added " + key,
        Hostname = key + ".example.internal",
        Port = 22,
        User = "someuser",
        IdentityFile = "~/.ssh/id_ed25519",
        Mount = new MountConfig
        {
            Mode = MountMode.OnDemand,
            Drive = drive,
            RemotePath = "/srv/data",
            VfsCacheMode = "writes",
            NetworkMode = true,
            IdleUnmountSeconds = 0,
        },
        Session = new SessionConfig { Autostart = false, Reconnect = true, Tmux = false, TabColor = "#445566", ColorScheme = "Campbell" },
        Probe = new ProbeConfig { IntervalSeconds = 30, DeepProbe = true },
    };

    private static void AssertSucceeded(HostConfigWriteResult result) =>
        Assert.True(result.Succeeded, $"write failed. Error='{result.Error}'; ValidationErrors=[{string.Join("; ", result.ValidationErrors)}]");

    private static string[] FilesIn(string directory) => Directory.GetFiles(directory).Order().ToArray();

    private sealed class Rig : IDisposable
    {
        public required HostConfigStore Store { get; init; }
        public required HostConfigWriter Writer { get; init; }
        public required FakeConfigFileReader Reader { get; init; }
        public required FakeConfigFileWatcher Watcher { get; init; }
        public required FakeTimeProvider Time { get; init; }
        public required RecordingDelayTimeProvider WriterTime { get; init; }
        public required HostConfigStoreOptions Options { get; init; }
        public required string ConfigPath { get; init; }
        public List<BosunConfig> Changes { get; } = [];
        public List<ConfigReloadFailedEventArgs> Failures { get; } = [];

        public string BackupPath => ConfigPath + ".bak";

        public static Rig Start(string directory, string initialToml = Base, Func<string, bool>? writerIdentityFileExists = null)
        {
            Directory.CreateDirectory(directory);
            var configPath = Path.Combine(directory, "hosts.toml");
            File.WriteAllText(configPath, initialToml);

            var reader = new FakeConfigFileReader { Source = () => File.ReadAllText(configPath) };
            var watcher = new FakeConfigFileWatcher();
            var time = new FakeTimeProvider();
            var options = new HostConfigStoreOptions();
            var store = HostConfigStore.Load("hosts.toml", reader, watcher, time, AlwaysExists, options);
            var writerTime = new RecordingDelayTimeProvider();

            var rig = new Rig
            {
                Store = store,
                Writer = new HostConfigWriter(configPath, store, writerIdentityFileExists ?? AlwaysExists, writerTime),
                Reader = reader,
                Watcher = watcher,
                Time = time,
                WriterTime = writerTime,
                Options = options,
                ConfigPath = configPath,
            };
            store.ConfigChanged += (_, e) => rig.Changes.Add(e.Config);
            store.ConfigReloadFailed += (_, e) => rig.Failures.Add(e);
            return rig;
        }

        /// <summary>The user changes the file and the watcher reports it; the debounce runs out.</summary>
        public void ExternalEdit(string text)
        {
            File.WriteAllText(ConfigPath, text);
            Watcher.RaiseChanged();
            Time.Advance(Options.DebounceDelay);
        }

        /// <summary>The user changes the file and NO event reaches the store.</summary>
        public void SilentEdit(string text) => File.WriteAllText(ConfigPath, text);

        public void Dispose() => Store.Dispose();
    }

    // -- criterion 2: Bosun's own echo, several events, undo ----------------------------------------

    /// <summary>A rename-over can raise several events for one save, and they can land in separate
    /// debounce windows. The old one-shot suppression was used up by the first.</summary>
    [Fact]
    public async Task SeveralEventsForOneOfBosunsOwnSaves_NeverReprocessThatSave()
    {
        using var rig = Rig.Start(_directory);
        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update));
        Assert.Single(rig.Changes);
        var afterSave = rig.Store.Current;

        for (var burst = 0; burst < 3; burst++)
        {
            rig.Watcher.RaiseChanged();
            rig.Watcher.RaiseChanged();
            rig.Time.Advance(rig.Options.DebounceDelay);
        }

        Assert.Single(rig.Changes);
        Assert.Same(afterSave, rig.Store.Current);
        Assert.Empty(rig.Failures);
    }

    /// <summary>The report's scenario: the save's own rename raised no event, so nothing consumed the text
    /// Bosun wrote; the user edits in place, then undoes back to exactly that text. The undo is a change.</summary>
    [Fact]
    public async Task AnEditThenAnUndoBackToTheTextBosunLastWrote_BothReload()
    {
        using var rig = Rig.Start(_directory);
        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update));
        var written = File.ReadAllText(rig.ConfigPath);
        Assert.Contains("added", rig.Store.Current.Hosts.Keys);

        var edited = written.Replace("nas.example.internal", "nas-edited.example.internal", StringComparison.Ordinal);
        rig.ExternalEdit(edited);
        Assert.Equal("nas-edited.example.internal", rig.Store.Current.Hosts["nas"].Hostname);

        rig.ExternalEdit(written); // the undo

        Assert.Equal("nas.example.internal", rig.Store.Current.Hosts["nas"].Hostname);
        Assert.Contains("added", rig.Store.Current.Hosts.Keys);
        Assert.Equal(3, rig.Changes.Count); // the save, the edit, the undo
        Assert.Empty(rig.Failures);
    }

    [Fact]
    public async Task AnInvalidEditThenAnUndoBackToTheTextBosunLastWrote_ClearsTheFailureAndAllowsSaves()
    {
        using var rig = Rig.Start(_directory);
        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update));
        var written = File.ReadAllText(rig.ConfigPath);
        var changesBefore = rig.Changes.Count;

        rig.ExternalEdit(written.Replace("\"writes\"", "\"off\"", StringComparison.Ordinal));
        Assert.Single(rig.Failures);
        Assert.False((await rig.Writer.SaveHostAsync(NewHost("second", "Q:"), HostSaveMode.Update)).Succeeded);

        rig.ExternalEdit(written); // the undo

        // The failure is over: ConfigChanged is how the health issue clears, and saves work again.
        Assert.Equal(changesBefore + 1, rig.Changes.Count);

        Assert.Contains("added", rig.Changes[^1].Hosts.Keys);
        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost("second", "Q:"), HostSaveMode.Update));
        Assert.Contains("second", ConfigParser.Parse(File.ReadAllText(rig.ConfigPath), "x").Hosts.Keys);
    }

    [Fact]
    public async Task AFailedEditUndoneToTheTextTheStoreAlreadyHad_RaisesConfigChangedOnce_NotOnEveryEvent()
    {
        using var rig = Rig.Start(_directory);
        var original = Base;
        rig.ExternalEdit(original.Replace("\"writes\"", "\"off\"", StringComparison.Ordinal));
        Assert.Single(rig.Failures);
        var before = rig.Changes.Count;

        File.WriteAllText(rig.ConfigPath, original);
        rig.Watcher.RaiseChanged();
        rig.Time.Advance(rig.Options.DebounceDelay);
        rig.Watcher.RaiseChanged();
        rig.Time.Advance(rig.Options.DebounceDelay);

        Assert.Equal(before + 1, rig.Changes.Count);
    }

    // -- criterion 3: the disk differs from the loaded text and no event arrived ----------------------

    [Fact]
    public async Task SaveHostAsync_WhenTheFileChangedWithNoEvent_RefusesAndWritesNothing()
    {
        using var rig = Rig.Start(_directory);
        var outside = Base.Replace("nas.example.internal", "nas-outside.example.internal", StringComparison.Ordinal);
        rig.SilentEdit(outside);
        var filesBefore = FilesIn(_directory);

        var result = await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update);

        Assert.False(result.Succeeded);
        Assert.Empty(result.ValidationErrors);
        Assert.StartsWith("Nothing was saved. ", result.Error, StringComparison.Ordinal);
        Assert.Contains(rig.ConfigPath, result.Error, StringComparison.Ordinal);
        Assert.Contains("changed outside Bosun", result.Error, StringComparison.Ordinal);
        Assert.Equal(outside, File.ReadAllText(rig.ConfigPath));
        Assert.Equal(filesBefore, FilesIn(_directory)); // no .bak, no temp file
        Assert.DoesNotContain("added", rig.Store.Current.Hosts.Keys);
        Assert.Empty(rig.Changes);
    }

    [Fact]
    public async Task DeleteHostAsync_WhenTheFileChangedWithNoEvent_RefusesAndWritesNothing()
    {
        using var rig = Rig.Start(_directory);
        var outside = Base.Replace("nas.example.internal", "nas-outside.example.internal", StringComparison.Ordinal);
        rig.SilentEdit(outside);
        var filesBefore = FilesIn(_directory);

        var result = await rig.Writer.DeleteHostAsync("nas");

        Assert.False(result.Succeeded);
        Assert.Contains("changed outside Bosun", result.Error, StringComparison.Ordinal);
        Assert.Equal(outside, File.ReadAllText(rig.ConfigPath));
        Assert.Equal(filesBefore, FilesIn(_directory));
        Assert.Contains("nas", rig.Store.Current.Hosts.Keys);
    }

    /// <summary>The refusal also starts the reload the missed event should have, so the user's retry works
    /// and is built from the outside edit rather than losing it.</summary>
    [Fact]
    public async Task AfterTheRefusal_TheStoreCatchesUp_AndTheRetrySucceedsFromTheOutsideEdit()
    {
        using var rig = Rig.Start(_directory);
        var outside = Base.Replace("nas.example.internal", "nas-outside.example.internal", StringComparison.Ordinal);
        rig.SilentEdit(outside);
        Assert.False((await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update)).Succeeded);

        rig.Time.Advance(rig.Options.DebounceDelay); // the reload the refusal started
        Assert.Equal("nas-outside.example.internal", rig.Store.Current.Hosts["nas"].Hostname);

        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update));
        var written = ConfigParser.Parse(File.ReadAllText(rig.ConfigPath), "x");
        Assert.Equal("nas-outside.example.internal", written.Hosts["nas"].Hostname);
        Assert.Contains("added", written.Hosts.Keys);
    }

    [Fact]
    public async Task ARefusalMadeWhileTheReloadItStartedIsPending_ResolvesWhenThatReloadFinishes()
    {
        // A second save straight after the refusal waits for the reload the first one started, then works.
        using var rig = Rig.Start(_directory);
        rig.SilentEdit(Base.Replace("nas.example.internal", "nas-outside.example.internal", StringComparison.Ordinal));
        Assert.False((await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update)).Succeeded);

        var retry = rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update);
        Assert.False(retry.IsCompleted);

        rig.Time.Advance(rig.Options.DebounceDelay);
        AssertSucceeded(await retry.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task SaveHostAsync_WhenTheFileWasDeleted_RefusesDoesNotRecreateItAndSaysSo()
    {
        using var rig = Rig.Start(_directory);
        File.Delete(rig.ConfigPath);

        var result = await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update);

        Assert.False(result.Succeeded);
        Assert.Contains("no longer exists", result.Error, StringComparison.Ordinal);
        Assert.Contains(rig.ConfigPath, result.Error, StringComparison.Ordinal);
        Assert.Empty(FilesIn(_directory));
        Assert.DoesNotContain("added", rig.Store.Current.Hosts.Keys);
    }

    [Fact]
    public async Task DeleteHostAsync_WhenTheFileWasDeleted_RefusesAndDoesNotRecreateIt()
    {
        using var rig = Rig.Start(_directory);
        File.Delete(rig.ConfigPath);

        var result = await rig.Writer.DeleteHostAsync("nas");

        Assert.False(result.Succeeded);
        Assert.Contains("no longer exists", result.Error, StringComparison.Ordinal);
        Assert.Empty(FilesIn(_directory));
    }

    [Fact]
    public async Task OnceTheDeletedFileIsRestored_SavesWorkAgain()
    {
        using var rig = Rig.Start(_directory);
        File.Delete(rig.ConfigPath);
        Assert.False((await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update)).Succeeded);
        rig.Time.Advance(rig.Options.DebounceDelay); // the reload the refusal started: the file is still missing

        // The user puts the same text back; the watcher sees it appear.
        rig.ExternalEdit(Base);
        rig.Time.Advance(rig.Options.ReadRetryDelay);

        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update));
    }

    [Fact]
    public async Task SaveHostAsync_WhenTheFileCannotBeReadToCheckIt_RefusesAndWritesNothing()
    {
        using var rig = Rig.Start(_directory);
        // A hold that outlasts every retry (the first look and each of the writer's five delays): one that
        // lifts in time is retried, not refused (TransientUnreadableFileTests).
        for (var i = 0; i < 6; i++)
        {
            rig.Reader.EnqueueThrow(new IOException("The process cannot access the file because it is being used by another process."));
        }

        var before = File.ReadAllBytes(rig.ConfigPath);
        var filesBefore = FilesIn(_directory);

        var result = await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update);

        Assert.False(result.Succeeded);
        Assert.Contains("could not be read", result.Error, StringComparison.Ordinal);
        Assert.Contains("being used by another process", result.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(rig.ConfigPath));
        Assert.Equal(filesBefore, FilesIn(_directory));
    }

    /// <summary>The check is repeated just before the replace, because validating, serialising and flushing
    /// the temp file take time. The second read here (the first is the up-front check) sees a change.</summary>
    [Fact]
    public async Task AChangeLandingAfterTheUpFrontCheck_IsCaughtBeforeTheReplace()
    {
        using var rig = Rig.Start(_directory);
        var before = File.ReadAllBytes(rig.ConfigPath);
        rig.Reader.EnqueueResult(Base);                       // up-front check: unchanged
        rig.Reader.EnqueueResult(Base + "\n# sneaked in\n");  // last look: changed

        var result = await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update);

        Assert.False(result.Succeeded);
        Assert.Contains("changed outside Bosun", result.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(rig.ConfigPath));
        Assert.Equal(new[] { rig.ConfigPath }, FilesIn(_directory)); // no .bak, and the temp file is gone
        Assert.Empty(rig.Changes);
    }

    [Fact]
    public async Task ASaveThatFollowsAHandEditTheWatcherDidReport_StillBuildsFromIt()
    {
        // The existing protection must be unaffected: reported edits are loaded, then saved over cleanly.
        using var rig = Rig.Start(_directory);
        rig.ExternalEdit(Base.Replace("NAS", "NAS (hand edit)", StringComparison.Ordinal));

        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update));

        Assert.Equal("NAS (hand edit)", ConfigParser.Parse(File.ReadAllText(rig.ConfigPath), "x").Hosts["nas"].DisplayName);
    }

    [Fact]
    public async Task TwoSavesInARow_AreNotMistakenForOutsideChanges()
    {
        // After the first save, "what was loaded" is what Bosun wrote, which is what is on disk.
        using var rig = Rig.Start(_directory);
        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost("first", "P:"), HostSaveMode.Update));
        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost("second", "Q:"), HostSaveMode.Update));
        AssertSucceeded(await rig.Writer.DeleteHostAsync("first"));
    }

    // -- an outside edit that lands and is reloaded WHILE a write is being prepared ---------------------

    /// <summary>
    /// Holds a write inside validation. <see cref="HostConfigWriter"/> calls its <c>identityFileExists</c>
    /// callback while validating the candidate, after it has built that candidate from the settled
    /// snapshot and before it writes a byte, so blocking the first call there parks the write exactly
    /// where an outside edit can land and be reloaded behind its back, deterministically and with no
    /// sleeps.
    /// </summary>
    private sealed class ValidationHold : IDisposable
    {
        private readonly ManualResetEventSlim _entered = new(false);
        private readonly ManualResetEventSlim _release = new(false);
        private int _armed;

        public bool Callback(string _)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                _entered.Set();
                _release.Wait(TimeSpan.FromSeconds(30));
            }

            return true;
        }

        /// <summary>The next call to the callback blocks until <see cref="Release"/>.</summary>
        public void Arm() => Volatile.Write(ref _armed, 1);

        public void WaitUntilEntered() =>
            Assert.True(_entered.Wait(TimeSpan.FromSeconds(30)), "the write never reached validation");

        public void Release() => _release.Set();

        public void Dispose()
        {
            _release.Set();
            _entered.Dispose();
            _release.Dispose();
        }
    }

    /// <summary>
    /// The write is built from the settled snapshot (the config and the text it was loaded from). An outside
    /// edit lands and is reloaded while the write is parked in validation: the store now holds the edit and
    /// the disk matches the store, so a last look that compared the disk with the store's CURRENT text would
    /// pass, and the candidate built from the OLD configuration would erase the edit. The last look compares
    /// with the snapshot's text, so the save is refused and the edit stays.
    /// </summary>
    [Fact]
    public async Task SaveHostAsync_WhenAnOutsideEditLandsAndIsReloadedWhileItIsBeingValidated_RefusesAndKeepsTheEdit()
    {
        using var hold = new ValidationHold();
        using var rig = Rig.Start(_directory, writerIdentityFileExists: hold.Callback);
        hold.Arm();

        var save = Task.Run(() => rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update));
        hold.WaitUntilEntered();

        var outside = Base.Replace("nas.example.internal", "nas-outside.example.internal", StringComparison.Ordinal);
        rig.ExternalEdit(outside);
        Assert.Equal("nas-outside.example.internal", rig.Store.Current.Hosts["nas"].Hostname); // reloaded
        Assert.Single(rig.Changes);

        hold.Release();
        var result = await save.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(result.Succeeded);
        Assert.Empty(result.ValidationErrors);
        Assert.StartsWith("Nothing was saved. ", result.Error, StringComparison.Ordinal);
        Assert.Contains("changed outside Bosun", result.Error, StringComparison.Ordinal);
        Assert.Equal(outside, File.ReadAllText(rig.ConfigPath));
        Assert.Equal(new[] { rig.ConfigPath }, FilesIn(_directory)); // no .bak, no temp file
        Assert.Single(rig.Changes);                                  // and nothing was adopted

        // The store already has the edit, so no reload is pending and the retry needs no waiting; it is built
        // from the edit.
        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update));
        var written = ConfigParser.Parse(File.ReadAllText(rig.ConfigPath), "x");
        Assert.Equal("nas-outside.example.internal", written.Hosts["nas"].Hostname);
        Assert.Contains("added", written.Hosts.Keys);
    }

    /// <summary>The same for a delete. It validates the candidate through the same callback; the
    /// host that stays ("other") is what gets validated, so the setup saves one first.</summary>
    [Fact]
    public async Task DeleteHostAsync_WhenAnOutsideEditLandsAndIsReloadedWhileItIsBeingValidated_RefusesAndKeepsTheEdit()
    {
        using var hold = new ValidationHold();
        using var rig = Rig.Start(_directory, writerIdentityFileExists: hold.Callback);
        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost("other", "Q:"), HostSaveMode.Update));
        var backupBefore = File.ReadAllBytes(rig.BackupPath);
        var changesBefore = rig.Changes.Count;
        hold.Arm();

        var delete = Task.Run(() => rig.Writer.DeleteHostAsync("nas"));
        hold.WaitUntilEntered();

        var outside = File.ReadAllText(rig.ConfigPath)
            .Replace("nas.example.internal", "nas-outside.example.internal", StringComparison.Ordinal);
        Assert.NotEqual(File.ReadAllText(rig.ConfigPath), outside);
        rig.ExternalEdit(outside);
        Assert.Equal("nas-outside.example.internal", rig.Store.Current.Hosts["nas"].Hostname); // reloaded
        Assert.Equal(changesBefore + 1, rig.Changes.Count);

        hold.Release();
        var result = await delete.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(result.Succeeded);
        Assert.Contains("changed outside Bosun", result.Error, StringComparison.Ordinal);
        Assert.Equal(outside, File.ReadAllText(rig.ConfigPath));
        Assert.Equal(backupBefore, File.ReadAllBytes(rig.BackupPath)); // no new backup
        Assert.Equal(new[] { rig.ConfigPath, rig.BackupPath }, FilesIn(_directory));
        Assert.Equal(changesBefore + 1, rig.Changes.Count);
        Assert.Contains("nas", rig.Store.Current.Hosts.Keys);
    }

    // -- criterion 4: one backup --------------------------------------------------------------------

    [Fact]
    public async Task ASaveLeavesTheFileAsItWasBefore_InHostsTomlBak()
    {
        using var rig = Rig.Start(_directory);
        var before = File.ReadAllBytes(rig.ConfigPath);

        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update));

        Assert.Equal(before, File.ReadAllBytes(rig.BackupPath));
        Assert.NotEqual(before, File.ReadAllBytes(rig.ConfigPath));
        Assert.Equal(new[] { rig.ConfigPath, rig.BackupPath }, FilesIn(_directory));
    }

    [Fact]
    public async Task EachSaveReplacesTheBackup_SoItAlwaysHoldsTheContentJustBeforeTheLatestSave()
    {
        using var rig = Rig.Start(_directory);
        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost("first", "P:"), HostSaveMode.Update));
        var afterFirst = File.ReadAllBytes(rig.ConfigPath);

        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost("second", "Q:"), HostSaveMode.Update));

        Assert.Equal(afterFirst, File.ReadAllBytes(rig.BackupPath));
        Assert.Equal(new[] { rig.ConfigPath, rig.BackupPath }, FilesIn(_directory)); // one backup, not a series
    }

    [Fact]
    public async Task ADeleteMakesTheBackupToo()
    {
        using var rig = Rig.Start(_directory);
        var before = File.ReadAllBytes(rig.ConfigPath);
        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update));

        AssertSucceeded(await rig.Writer.DeleteHostAsync("added"));

        Assert.NotEqual(before, File.ReadAllBytes(rig.BackupPath)); // it is the post-first-save text now
        Assert.Contains("added", ConfigParser.Parse(File.ReadAllText(rig.BackupPath), "x").Hosts.Keys);
        Assert.DoesNotContain("added", ConfigParser.Parse(File.ReadAllText(rig.ConfigPath), "x").Hosts.Keys);
    }

    /// <summary>A save regenerates the whole file from the model, so a hand-written file's comments are
    /// not in the result. (Confirmed here, not just read off the code.) The backup is what keeps them.</summary>
    [Fact]
    public async Task ASaveDropsTheHandWrittenComments_ButTheBackupKeepsThemByteForByte()
    {
        var handWritten = "# My notes about the NAS: do not delete\n" + Base.Replace(
            "hostname      = \"nas.example.internal\"", "hostname      = \"nas.example.internal\" # the old box", StringComparison.Ordinal);
        using var rig = Rig.Start(_directory, handWritten);
        var before = File.ReadAllBytes(rig.ConfigPath);

        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update));

        var after = File.ReadAllText(rig.ConfigPath);
        Assert.DoesNotContain("My notes", after, StringComparison.Ordinal);
        Assert.DoesNotContain("the old box", after, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(rig.BackupPath));
        Assert.Contains("My notes", File.ReadAllText(rig.BackupPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheFirstSaveAfterFirstRun_BacksUpTheTemplateAndWritesTheHost()
    {
        var template = FirstRunConfigTemplate.Content;
        using var rig = Rig.Start(_directory, template);
        Assert.Empty(rig.Store.Current.Hosts);

        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update));

        Assert.Equal(template, File.ReadAllText(rig.BackupPath));
        Assert.Contains("added", ConfigParser.Parse(File.ReadAllText(rig.ConfigPath), "x").Hosts.Keys);
    }

    [Fact]
    public async Task ARefusedSave_MakesNoBackup()
    {
        using var rig = Rig.Start(_directory);
        rig.SilentEdit(Base + "\n# outside\n");

        Assert.False((await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update)).Succeeded);
        rig.Time.Advance(rig.Options.DebounceDelay); // the reload that refusal started: the store has caught up
        rig.SilentEdit(Base + "\n# outside again\n");
        Assert.False((await rig.Writer.DeleteHostAsync("nas")).Succeeded);

        Assert.Equal(new[] { rig.ConfigPath }, FilesIn(_directory));
    }

    [Fact]
    public async Task AValidationFailure_MakesNoBackup()
    {
        using var rig = Rig.Start(_directory);

        var result = await rig.Writer.SaveHostAsync(NewHost(drive: "C:"), HostSaveMode.Update);

        Assert.False(result.Succeeded);
        Assert.Equal(new[] { rig.ConfigPath }, FilesIn(_directory));
    }

    /// <summary>The deliberate outcome of a backup that cannot be made: the save is refused, nothing is
    /// written, and the message says why. (Here <c>hosts.toml.bak</c> is a directory, which a file cannot
    /// replace.)</summary>
    [Fact]
    public async Task WhenTheBackupCannotBeMade_TheSaveIsRefused_NothingIsWritten_AndNoTempFileIsLeft()
    {
        using var rig = Rig.Start(_directory);
        Directory.CreateDirectory(rig.BackupPath);
        var before = File.ReadAllBytes(rig.ConfigPath);

        var result = await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update);

        Assert.False(result.Succeeded);
        Assert.Empty(result.ValidationErrors);
        Assert.StartsWith("Nothing was saved. ", result.Error, StringComparison.Ordinal);
        Assert.Contains("backup", result.Error, StringComparison.Ordinal);
        Assert.Contains(rig.BackupPath, result.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(rig.ConfigPath));
        Assert.Equal(new[] { rig.ConfigPath }, Directory.GetFiles(_directory)); // no temp files; the .bak is the directory
        Assert.Empty(Directory.GetFileSystemEntries(rig.BackupPath));
        Assert.DoesNotContain("added", rig.Store.Current.Hosts.Keys);
        Assert.Empty(rig.Changes);
        Assert.Equal(5, rig.WriterTime.Delays.Count); // retried a bounded number of times, then reported
    }

    [Fact]
    public async Task WhenTheBackupCannotBeMade_ADeleteIsRefusedToo()
    {
        using var rig = Rig.Start(_directory);
        Directory.CreateDirectory(rig.BackupPath);
        var before = File.ReadAllBytes(rig.ConfigPath);

        var result = await rig.Writer.DeleteHostAsync("nas");

        Assert.False(result.Succeeded);
        Assert.Contains("backup", result.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(rig.ConfigPath));
        Assert.Contains("nas", rig.Store.Current.Hosts.Keys);
    }

    [Fact]
    public async Task OnceTheBackupProblemIsFixed_TheSaveWorks()
    {
        using var rig = Rig.Start(_directory);
        Directory.CreateDirectory(rig.BackupPath);
        Assert.False((await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update)).Succeeded);

        Directory.Delete(rig.BackupPath);

        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update));
        Assert.True(File.Exists(rig.BackupPath));
    }

    [Fact]
    public async Task ABackupHeldBrieflyByAnotherProgram_IsRetried_NotReportedAsAFailure()
    {
        using var rig = Rig.Start(_directory);
        File.WriteAllText(rig.BackupPath, "# an earlier backup\n");
        var hold = new FileStream(rig.BackupPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        rig.WriterTime.BeforeDelayCompletes = _ => hold.Dispose();

        try
        {
            AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update));
        }
        finally
        {
            hold.Dispose();
        }

        Assert.Single(rig.WriterTime.Delays);
        Assert.Equal(Base, File.ReadAllText(rig.BackupPath));
    }

    [Fact]
    public async Task TheBackupIsNotBackedUpAgainOrMistakenForAHostsToml_ByTheStore()
    {
        // The store never reads hosts.toml.bak: even a garbled one changes nothing it loads or reports.
        using var rig = Rig.Start(_directory);
        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Update));
        File.WriteAllText(rig.BackupPath, "this is = [not toml");

        AssertSucceeded(await rig.Writer.SaveHostAsync(NewHost("second", "Q:"), HostSaveMode.Update));

        Assert.Empty(rig.Failures);
        Assert.Contains("added", ConfigParser.Parse(File.ReadAllText(rig.BackupPath), "x").Hosts.Keys);
    }

    // -- criterion 1, end to end: the real watcher and the real store ---------------------------------

    /// <summary>The headline consequence of the bug. A real watcher, a real store and the real file: an
    /// outside program saves hosts.toml the way editors do (write a temp file, rename it over), and Bosun
    /// must load it. Before the fix no event arrived and Bosun carried on with the old text, so the next
    /// host-editor save erased the outside edit.</summary>
    [Fact]
    public async Task AnOutsideSaveByRenameOver_IsLoadedByTheRealStore_AndTheNextEditorSaveKeepsIt()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "hosts.toml");
        File.WriteAllText(path, Base);

        var options = new HostConfigStoreOptions { DebounceDelay = TimeSpan.FromMilliseconds(20), ReadRetryDelay = TimeSpan.FromMilliseconds(20) };
        using var store = HostConfigStore.Load(
            path, new FileConfigReader(), new FileSystemConfigWatcher(path), TimeProvider.System, AlwaysExists, options);
        var loaded = new TaskCompletionSource<BosunConfig>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.ConfigChanged += (_, e) => loaded.TrySetResult(e.Config);

        var temp = Path.Combine(_directory, "editor-temp.toml");
        File.WriteAllText(temp, Base.Replace("nas.example.internal", "nas-outside.example.internal", StringComparison.Ordinal));
        File.Move(temp, path, overwrite: true);

        var config = await loaded.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("nas-outside.example.internal", config.Hosts["nas"].Hostname);

        var writer = new HostConfigWriter(path, store, AlwaysExists);
        AssertSucceeded(await writer.SaveHostAsync(NewHost(), HostSaveMode.Update).WaitAsync(TimeSpan.FromSeconds(30)));
        var written = ConfigParser.Parse(File.ReadAllText(path), "x");
        Assert.Equal("nas-outside.example.internal", written.Hosts["nas"].Hostname);
        Assert.Contains("added", written.Hosts.Keys);
    }

    /// <summary>Same, but nobody tells the store at all (the watcher is a fake that never fires): the
    /// writer's own comparison of the disk with what was loaded stops the save.</summary>
    [Fact]
    public async Task WithARealStoreAndNoEventAtAll_TheSaveStillRefusesToOverwriteAnOutsideEdit()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "hosts.toml");
        File.WriteAllText(path, Base);
        using var store = HostConfigStore.Load(
            path, new FileConfigReader(), new FakeConfigFileWatcher(), TimeProvider.System, AlwaysExists);
        var writer = new HostConfigWriter(path, store, AlwaysExists);

        var outside = Base.Replace("nas.example.internal", "nas-outside.example.internal", StringComparison.Ordinal);
        File.WriteAllText(path, outside);

        var result = await writer.SaveHostAsync(NewHost(), HostSaveMode.Update);

        Assert.False(result.Succeeded);
        Assert.Contains("changed outside Bosun", result.Error, StringComparison.Ordinal);
        Assert.Equal(outside, File.ReadAllText(path));
    }
}
