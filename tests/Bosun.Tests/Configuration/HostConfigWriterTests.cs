using System.Security.AccessControl;
using System.Security.Principal;
using Bosun.Configuration;
using Bosun.Tests.Configuration.Fakes;

namespace Bosun.Tests.Configuration;

/// <summary>
/// Covers bs-ww9.8 / ADR-019's <see cref="HostConfigWriter"/>: validate-before-write, atomic
/// writes to a real (test-owned, temp) file, and the self-write coordination with
/// <see cref="HostConfigStore"/> that keeps its own atomic write from being reprocessed as an
/// external change.
/// </summary>
/// <remarks>
/// The <see cref="HostConfigStore"/> half of every harness here uses the same
/// <see cref="FakeConfigFileReader"/>/<see cref="FakeConfigFileWatcher"/>/<see cref="FakeTimeProvider"/>
/// combination <c>HostConfigStoreTests</c> established -- fully deterministic, no real timing.
/// <see cref="HostConfigWriter"/>'s OWN file I/O, by contrast, targets a REAL file under a
/// per-test temp directory (never the maintainer's real, gitignored <c>config/hosts.toml</c>) --
/// the pattern <c>BosunHostFactoryTests</c> established for exercising real disk I/O safely from
/// a worktree. The two are deliberately decoupled: the fake reader/watcher drive what the STORE
/// believes is on disk, while the writer's temp-path is where this test suite verifies what
/// actually LANDS on disk. A test that needs both in agreement sets
/// <c>harness.Reader.Content</c> to the real bytes <see cref="HostConfigWriter"/> just wrote,
/// exactly as <c>HostConfigStoreTests</c> already simulates "the file changed" by hand.
/// </remarks>
public sealed class HostConfigWriterTests : IDisposable
{
    private static readonly Func<string, bool> AlwaysExists = _ => true;
    private static readonly Func<string, bool> NeverExists = _ => false;

    private const string ValidTwoHostToml = """
        [global]
        rclone_rc_port                  = 5599
        probe_timeout_seconds           = 7
        failures_before_unmount         = 4
        backoff_seconds                 = [3, 9, 27]
        mounted_probe_interval_seconds  = 45
        suspend_unmount_timeout_seconds = 6
        start_with_windows              = false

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
          tmux         = true
          tmux_session = "main"
          tab_color    = "#2D5F3F"
          color_scheme = "Campbell"

          [hosts.nas.probe]
          interval_seconds = 60
          deep_probe       = true

        [hosts.jump]
        display_name  = "Jump"
        hostname      = "jump.example.com"
        port          = 22
        user          = "someuser"
        identity_file = "~/.ssh/id_ed25519"

          [hosts.jump.mount]
          mode = "none"

          [hosts.jump.session]
          autostart    = true
          reconnect    = true
          tmux         = false
          tab_color    = "#3A4A6B"
          color_scheme = "Campbell"

          [hosts.jump.probe]
          interval_seconds = 0
          deep_probe       = false
        """;

    private readonly string _tempDirectory =
        Path.Combine(Path.GetTempPath(), "bosun-tests", "config-writer", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    private static HostConfig ValidNewHost(string key = "new-host", string drive = "P:") => new()
    {
        Key = key,
        DisplayName = "New Host",
        Hostname = "new-host.example.internal",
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
        Session = new SessionConfig
        {
            Autostart = false,
            Reconnect = true,
            Tmux = false,
            TabColor = "#445566",
            ColorScheme = "Campbell",
        },
        Probe = new ProbeConfig { IntervalSeconds = 30, DeepProbe = true },
    };

    /// <summary>
    /// <c>Assert.True(result.Succeeded)</c> says nothing about WHY a write failed; this reports the
    /// writer's own diagnosis (I/O message or validation errors), so a rare environmental failure
    /// names its mechanism instead of arriving as a bare "Expected: True, Actual: False" (bs-8e6).
    /// </summary>
    private static void AssertSucceeded(HostConfigWriteResult result) =>
        Assert.True(
            result.Succeeded,
            $"write failed. Error='{result.Error}'; ValidationErrors=[{string.Join("; ", result.ValidationErrors)}]");

    // -- validation runs before the write ------------------------------------------------------

    [Fact]
    public async Task SaveHostAsync_HostThatWouldFailValidation_ReturnsInvalidAndWritesNothing()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);

        // C: is reserved -- guaranteed rejected by ConfigValidator regardless of any other rule.
        var badHost = ValidNewHost(drive: "C:");

        var result = await harness.Writer.SaveHostAsync(badHost, HostSaveMode.Add);

        Assert.False(result.Succeeded);
        Assert.NotEmpty(result.ValidationErrors);
        Assert.Contains(result.ValidationErrors, e => e.Rule == "invalid-drive-letter");
        // The file already on disk (pre-seeded by the harness, exactly as a real hosts.toml
        // would already exist before any save) must be byte-for-byte untouched -- and no temp
        // file must have been left behind either, since validation must refuse before ANY I/O.
        Assert.Equal(ValidTwoHostToml, File.ReadAllText(harness.ConfigPath));
        Assert.Single(Directory.GetFiles(_tempDirectory));
        Assert.False(harness.Store.Current.Hosts.ContainsKey("new-host"));
    }

    [Fact]
    public async Task SaveHostAsync_DriveCollisionWithAnExistingHost_ReturnsInvalid()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);

        var badHost = ValidNewHost(drive: "N:"); // already claimed by "nas"

        var result = await harness.Writer.SaveHostAsync(badHost, HostSaveMode.Add);

        Assert.False(result.Succeeded);
        Assert.Contains(result.ValidationErrors, e => e.Rule == "drive-collision");
    }

    [Fact]
    public async Task SaveHostAsync_IdentityFileThatDoesNotExistPerTheInjectedCheck_ReturnsInvalid()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory, identityFileExists: NeverExists);

        var result = await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

        Assert.False(result.Succeeded);
        Assert.Contains(result.ValidationErrors, e => e.Rule == "identity-file-not-found");
    }

    // -- the write itself is atomic and lands real bytes ---------------------------------------

    [Fact]
    public async Task SaveHostAsync_ValidHost_WritesAFileThatParsesAndValidatesCleanly()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);

        var result = await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

        AssertSucceeded(result);
        Assert.True(File.Exists(harness.ConfigPath));

        var written = File.ReadAllText(harness.ConfigPath);
        var reparsed = ConfigParser.Parse(written, "written");
        Assert.True(reparsed.Hosts.ContainsKey("new-host"));
        Assert.True(reparsed.Hosts.ContainsKey("nas"));
        Assert.True(reparsed.Hosts.ContainsKey("jump"));
        Assert.Empty(ConfigValidator.Validate(reparsed, AlwaysExists).Errors);
    }

    [Fact]
    public async Task SaveHostAsync_SuccessfulWrite_LeavesNoTempFileBehind()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);

        await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

        // hosts.toml and its one backup (bs-425x); nothing else.
        Assert.Equal(new[] { harness.ConfigPath, harness.ConfigPath + ".bak" }, FilesIn(_tempDirectory));
    }

    /// <summary>
    /// The atomicity contract: if the final rename cannot complete for any reason, the file at
    /// <c>hosts.toml</c>'s path must be found EXACTLY as it was before the attempt -- never
    /// truncated, never partially overwritten. Forces that failure by holding the target file
    /// open with a share mode that blocks a rename onto it, which fails
    /// <c>File.Move(..., overwrite: true)</c> with an <see cref="IOException"/> -- proving the
    /// write only ever touches a separate temp path until the swap actually succeeds.
    /// </summary>
    [Fact]
    public async Task SaveHostAsync_DestinationLockedSoTheRenameCannotComplete_LeavesOriginalFileIntact()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        var originalBytes = File.ReadAllText(harness.ConfigPath);

        using (new FileStream(harness.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var result = await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

            Assert.False(result.Succeeded);
            Assert.NotNull(result.Error);
        }

        Assert.Equal(originalBytes, File.ReadAllText(harness.ConfigPath));
        // The failed attempt's temp file must not litter the directory either. (The backup was made
        // before the replace was tried, and holds what hosts.toml still holds.)
        Assert.DoesNotContain(Directory.GetFiles(_tempDirectory), f => f != harness.ConfigPath && f != harness.ConfigPath + ".bak");
        // A lock that never lifts is retried a bounded number of times, then reported -- not forever.
        Assert.Equal(5, harness.WriterTime.Delays.Count);
    }

    /// <summary>
    /// bs-8e6. Something else (an antivirus scanner, the search indexer) briefly holds the
    /// existing <c>hosts.toml</c> open without delete-sharing, so the final replace is refused
    /// with "Access to the path is denied" although nothing is wrong with the file. The writer
    /// must back off and replace it once the hold lifts, rather than reporting a failed save.
    /// The hold is real (an open handle on the real file), and is released at the exact moment the
    /// writer first backs off, so the ordering is deterministic and nothing waits on a clock.
    /// </summary>
    [Fact]
    public async Task SaveHostAsync_DestinationBrieflyHeldOpenByAnotherProcess_SucceedsOnceTheHoldLifts()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        var transientHold = new FileStream(harness.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        harness.WriterTime.BeforeDelayCompletes = _ => transientHold.Dispose();

        try
        {
            var result = await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

            AssertSucceeded(result);
            // It really did have to back off once -- otherwise this proved nothing about the retry.
            Assert.Single(harness.WriterTime.Delays);
        }
        finally
        {
            transientHold.Dispose();
        }

        var written = ConfigParser.Parse(File.ReadAllText(harness.ConfigPath), "written");
        Assert.True(written.Hosts.ContainsKey("new-host"));
        Assert.True(harness.Store.Current.Hosts.ContainsKey("new-host"));
        // and no temp file left behind: just hosts.toml and its backup
        Assert.Equal(new[] { harness.ConfigPath, harness.ConfigPath + ".bak" }, FilesIn(_tempDirectory));
    }

    /// <summary>
    /// A stronger, discriminating proof of atomicity than the locked-destination test above. That
    /// test forces a failure mode (destination locked) that a NAIVE direct-overwrite
    /// implementation happens to fail identically to a correct one, since the initial open for
    /// write is refused either way -- it cannot tell "writes to a temp file first" apart from
    /// "writes the target directly". This test can: <c>FileSystemRights.CreateFiles</c> denied on
    /// the directory blocks creating a NEW file there (the temp file a correct implementation
    /// needs) while leaving <c>WriteData</c> on the ALREADY-EXISTING target file untouched (a
    /// naive direct overwrite would sail right through). A correct temp-file-then-rename
    /// implementation must therefore fail here and leave <c>hosts.toml</c> completely untouched;
    /// an implementation that writes the target directly would not.
    /// </summary>
    [Fact]
    public async Task SaveHostAsync_DirectoryDeniesCreatingNewFiles_FailsWithoutTouchingTheExistingTarget()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        var originalBytes = File.ReadAllText(harness.ConfigPath);

        var sid = WindowsIdentity.GetCurrent().User!;
        var dirInfo = new DirectoryInfo(_tempDirectory);
        var security = dirInfo.GetAccessControl();
        var denyCreateFiles = new FileSystemAccessRule(
            sid,
            FileSystemRights.CreateFiles,
            InheritanceFlags.None,
            PropagationFlags.None,
            AccessControlType.Deny);
        security.AddAccessRule(denyCreateFiles);
        dirInfo.SetAccessControl(security);

        try
        {
            var result = await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

            Assert.False(result.Succeeded);
            Assert.NotNull(result.Error);
            Assert.Equal(originalBytes, File.ReadAllText(harness.ConfigPath));
            // Failing to create the temp file is a real permission problem, not a transient hold:
            // it must be reported at once, not retried.
            Assert.Empty(harness.WriterTime.Delays);
        }
        finally
        {
            // Must be lifted before the harness/temp-directory teardown, or Directory.Delete in
            // Dispose() fails the same way the write above was made to.
            security.RemoveAccessRule(denyCreateFiles);
            dirInfo.SetAccessControl(security);
        }
    }

    [Fact]
    public async Task SaveHostAsync_EditingAnExistingHost_ReplacesRatherThanDuplicates()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);

        var edited = harness.Store.Current.Hosts["nas"] with { Hostname = "nas-v2.example.internal" };
        var result = await harness.Writer.SaveHostAsync(edited, HostSaveMode.Update);

        AssertSucceeded(result);
        Assert.Equal(2, harness.Store.Current.Hosts.Count);
        Assert.Equal("nas-v2.example.internal", harness.Store.Current.Hosts["nas"].Hostname);
    }

    [Fact]
    public async Task SaveHostAsync_PreservesGlobalExactlyAsLoaded()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        var globalBefore = harness.Store.Current.Global;

        await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

        var globalAfter = harness.Store.Current.Global;
        Assert.Equal(globalBefore.RcloneRcPort, globalAfter.RcloneRcPort);
        Assert.Equal(globalBefore.ProbeTimeoutSeconds, globalAfter.ProbeTimeoutSeconds);
        Assert.Equal(globalBefore.FailuresBeforeUnmount, globalAfter.FailuresBeforeUnmount);
        Assert.Equal(globalBefore.BackoffSeconds, globalAfter.BackoffSeconds);
        Assert.Equal(globalBefore.MountedProbeIntervalSeconds, globalAfter.MountedProbeIntervalSeconds);
        Assert.Equal(globalBefore.SuspendUnmountTimeoutSeconds, globalAfter.SuspendUnmountTimeoutSeconds);
        Assert.Equal(globalBefore.StartWithWindows, globalAfter.StartWithWindows);
    }

    // -- self-write coordination with HostConfigStore -------------------------------------------

    [Fact]
    public async Task SaveHostAsync_UpdatesStoreCurrentImmediately_WithoutWaitingForTheDebounce()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);

        var result = await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

        AssertSucceeded(result);
        // No harness.Time.Advance(...) call anywhere -- if this passes, Current updated
        // synchronously from the write itself, not from the debounced file-watcher path.
        Assert.True(harness.Store.Current.Hosts.ContainsKey("new-host"));
    }

    [Fact]
    public async Task SaveHostAsync_FiresConfigChangedExactlyOnceForTheWrite()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        var changes = new List<BosunConfig>();
        harness.Store.ConfigChanged += (_, e) => changes.Add(e.Config);

        await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

        Assert.Single(changes);
        Assert.True(changes[0].Hosts.ContainsKey("new-host"));
    }

    /// <summary>
    /// The core hazard ADR-019 names: after <see cref="HostConfigWriter"/> writes, the file
    /// watcher WILL eventually notice (simulated here by pointing the fake reader/watcher at the
    /// exact bytes the writer just put on real disk and raising <c>Changed</c>). That must not be
    /// reprocessed as a second, independent change -- no second <c>ConfigChanged</c>, and
    /// <see cref="IHostConfigStore.Current"/> must stay the very same instance the write already
    /// produced rather than being replaced by a new, merely content-equal one.
    /// </summary>
    [Fact]
    public async Task WatcherCatchingUpToTheWriterSOwnWrite_IsSuppressedNotReprocessed()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        var changes = new List<BosunConfig>();
        harness.Store.ConfigChanged += (_, e) => changes.Add(e.Config);

        await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);
        Assert.Single(changes);
        var currentAfterWrite = harness.Store.Current;

        // Simulate the watcher catching up: the fake reader now serves exactly what landed on
        // real disk, and a Changed event fires, exactly as FileSystemConfigWatcher would in
        // production once it observes the writer's own rename.
        harness.Watcher.RaiseChanged();
        harness.Time.Advance(harness.Options.DebounceDelay);

        Assert.Single(changes); // still just the one from the write itself -- no second firing
        Assert.Same(currentAfterWrite, harness.Store.Current); // same instance, not a new equal one
    }

    /// <summary>
    /// The suppression must be scoped to the exact write, not a blanket "ignore the next
    /// change" -- a genuine external edit that lands instead of (or after) our own write must
    /// still be processed normally.
    /// </summary>
    [Fact]
    public async Task GenuineExternalEditAfterOurWrite_IsStillProcessedNormally()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        var changes = new List<BosunConfig>();
        harness.Store.ConfigChanged += (_, e) => changes.Add(e.Config);

        await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);
        Assert.Single(changes);

        // A real external edit -- different content from what the writer produced.
        File.WriteAllText(harness.ConfigPath, ValidTwoHostToml.Replace(
            "hostname      = \"nas.example.internal\"",
            "hostname      = \"nas-edited-externally.example.internal\"",
            StringComparison.Ordinal));
        harness.Watcher.RaiseChanged();
        harness.Time.Advance(harness.Options.DebounceDelay);

        Assert.Equal(2, changes.Count);
        Assert.Equal("nas-edited-externally.example.internal", harness.Store.Current.Hosts["nas"].Hostname);
    }

    // -- delete ---------------------------------------------------------------------------------

    [Fact]
    public async Task DeleteHostAsync_ExistingHost_RemovesItAndWritesTheRest()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);

        var result = await harness.Writer.DeleteHostAsync("jump");

        AssertSucceeded(result);
        Assert.False(harness.Store.Current.Hosts.ContainsKey("jump"));
        Assert.True(harness.Store.Current.Hosts.ContainsKey("nas"));

        var written = ConfigParser.Parse(File.ReadAllText(harness.ConfigPath), "written");
        Assert.False(written.Hosts.ContainsKey("jump"));
        Assert.True(written.Hosts.ContainsKey("nas"));
    }

    [Fact]
    public async Task DeleteHostAsync_UnknownHostKey_FailsWithAClearErrorAndWritesNothing()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);

        var result = await harness.Writer.DeleteHostAsync("does-not-exist");

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Error);
        Assert.Contains("does-not-exist", result.Error, StringComparison.Ordinal);
        Assert.Equal(2, harness.Store.Current.Hosts.Count);
    }

    // -- bs-kj5: never write over a file whose last reload failed ---------------------------------

    /// <summary>One broken rule (cache mode below the I6 minimum) in an otherwise valid file.</summary>
    private static readonly string HandEditedInvalid =
        ValidTwoHostToml.Replace("vfs_cache_mode       = \"writes\"", "vfs_cache_mode       = \"off\"", StringComparison.Ordinal);

    private const string HandEditedMalformed = "[hosts.nas\nthis is = [not toml";

    /// <summary>The user hand-edits hosts.toml: the bytes land on disk (what the writer would
    /// overwrite) and the store, told by its watcher, tries and fails to reload them.</summary>
    private static void HandEdit(Harness harness, string content)
    {
        File.WriteAllText(harness.ConfigPath, content);
        harness.Watcher.RaiseChanged();
        harness.Time.Advance(harness.Options.DebounceDelay);
    }

    private static string[] FilesIn(string directory) => Directory.GetFiles(directory).Order().ToArray();

    [Fact]
    public async Task SaveHostAsync_AfterAFailedReload_RefusesAndLeavesTheHandEditByteForByte()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        HandEdit(harness, HandEditedInvalid);
        var before = File.ReadAllBytes(harness.ConfigPath);
        var filesBefore = FilesIn(_tempDirectory);

        var result = await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

        Assert.False(result.Succeeded);
        Assert.Empty(result.ValidationErrors);
        Assert.Equal(before, File.ReadAllBytes(harness.ConfigPath));
        // No .bak, no temp file: nothing was written at all.
        Assert.Equal(filesBefore, FilesIn(_tempDirectory));
        Assert.False(harness.Store.Current.Hosts.ContainsKey("new-host"));
        Assert.Empty(harness.WriterTime.Delays);
    }

    [Fact]
    public async Task SaveHostAsync_AfterAFailedReload_TheMessageNamesTheFileEveryErrorAndWhatToDo()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        ConfigReloadFailedEventArgs? failure = null;
        harness.Store.ConfigReloadFailed += (_, e) => failure = e;
        HandEdit(harness, HandEditedInvalid);
        Assert.NotNull(failure);

        var result = await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

        var message = Assert.IsType<string>(result.Error);
        Assert.StartsWith("Nothing was saved. ", message, StringComparison.Ordinal);
        Assert.Contains(harness.ConfigPath, message, StringComparison.Ordinal);
        Assert.Contains("errors from its last edit", message, StringComparison.Ordinal);
        Assert.Contains("Fix the file, then save again.", message, StringComparison.Ordinal);
        Assert.NotEmpty(failure!.Errors);
        foreach (var error in failure.Errors)
        {
            Assert.Contains(error, message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SaveHostAsync_AfterAFailedReloadOfMalformedToml_AlsoRefuses()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        HandEdit(harness, HandEditedMalformed);
        var before = File.ReadAllBytes(harness.ConfigPath);

        var result = await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

        Assert.False(result.Succeeded);
        Assert.Contains("Nothing was saved.", result.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(harness.ConfigPath));
    }

    [Fact]
    public async Task DeleteHostAsync_AfterAFailedReload_RefusesAndLeavesTheHandEditByteForByte()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        HandEdit(harness, HandEditedInvalid);
        var before = File.ReadAllBytes(harness.ConfigPath);
        var filesBefore = FilesIn(_tempDirectory);

        var result = await harness.Writer.DeleteHostAsync("jump");

        Assert.False(result.Succeeded);
        Assert.Contains("Nothing was saved.", result.Error, StringComparison.Ordinal);
        Assert.Contains("Fix the file, then save again.", result.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(harness.ConfigPath));
        Assert.Equal(filesBefore, FilesIn(_tempDirectory));
        Assert.True(harness.Store.Current.Hosts.ContainsKey("jump"));
    }

    [Fact]
    public async Task AfterAFailedReload_ARefusalComesBeforeTheHostIsNotConfiguredCheck()
    {
        // The refusal is about the FILE, so it must not be masked by an answer about the (stale) model.
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        HandEdit(harness, HandEditedInvalid);

        var result = await harness.Writer.DeleteHostAsync("no-such-host");

        Assert.Contains("Nothing was saved.", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFurtherFailedEditKeepsRefusing_WithTheNewErrors()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        HandEdit(harness, HandEditedInvalid);
        ConfigReloadFailedEventArgs? latest = null;
        harness.Store.ConfigReloadFailed += (_, e) => latest = e;
        HandEdit(harness, HandEditedMalformed);

        var result = await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

        Assert.False(result.Succeeded);
        Assert.NotNull(latest);
        Assert.Equal(ConfigReloadFailureReason.ParseFailed, latest!.Reason);
        foreach (var error in latest.Errors)
        {
            Assert.Contains(error, result.Error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SavesWorkAgain_OnceALaterReloadSucceeds()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        HandEdit(harness, HandEditedInvalid);
        Assert.False((await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add)).Succeeded);

        // The user fixes the file.
        HandEdit(harness, ValidTwoHostToml);

        var result = await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

        AssertSucceeded(result);
        var written = ConfigParser.Parse(File.ReadAllText(harness.ConfigPath), "written");
        Assert.True(written.Hosts.ContainsKey("new-host"));
        Assert.True(written.Hosts.ContainsKey("nas"));
        Assert.True(written.Hosts.ContainsKey("jump"));
    }

    [Fact]
    public async Task DeletesWorkAgain_OnceALaterReloadSucceeds()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        HandEdit(harness, HandEditedInvalid);
        HandEdit(harness, ValidTwoHostToml);

        var result = await harness.Writer.DeleteHostAsync("jump");

        AssertSucceeded(result);
        Assert.DoesNotContain("jump", ConfigParser.Parse(File.ReadAllText(harness.ConfigPath), "written").Hosts.Keys);
    }

    [Fact]
    public async Task AReloadThatRecoversToDifferentContent_IsWhatTheNextSaveBuildsFrom()
    {
        // After recovery the model is the user's fixed file, not the one from before the mistake.
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        HandEdit(harness, HandEditedInvalid);
        var fixedByHand = ValidTwoHostToml.Replace("Jump", "Jump (renamed by hand)", StringComparison.Ordinal);
        HandEdit(harness, fixedByHand);

        AssertSucceeded(await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add));

        var written = ConfigParser.Parse(File.ReadAllText(harness.ConfigPath), "written");
        Assert.Equal("Jump (renamed by hand)", written.Hosts["jump"].DisplayName);
    }

    /// <summary>
    /// The race the issue's "stale good state" worry is about: a hand edit has been saved but the
    /// store's debounce timer has not fired, so <c>Current</c> still describes the file from before the
    /// edit and no failure is recorded yet. A save arriving in that gap must not be built from the
    /// stale model. It waits for the reload's outcome, and then refuses (this one is invalid).
    /// </summary>
    [Fact]
    public async Task SaveHostAsync_WhileAHandEditIsStillBeingReloaded_WaitsForTheOutcomeThenRefuses()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        File.WriteAllText(harness.ConfigPath, HandEditedInvalid);
        harness.Watcher.RaiseChanged(); // notification seen; the debounce timer has not fired
        var before = File.ReadAllBytes(harness.ConfigPath);

        var save = harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

        Assert.False(save.IsCompleted, "the save must wait for the reload's outcome, not run on the stale model");
        Assert.Equal(before, File.ReadAllBytes(harness.ConfigPath));

        harness.Time.Advance(harness.Options.DebounceDelay);
        var result = await save.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(result.Succeeded);
        Assert.Contains("Nothing was saved.", result.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(harness.ConfigPath));
    }

    [Fact]
    public async Task SaveHostAsync_WhileAHandEditIsStillBeingReloaded_AndItTurnsOutValid_BuildsFromTheHandEdit()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        var validHandEdit = ValidTwoHostToml.Replace("Jump", "Jump (hand edit)", StringComparison.Ordinal);
        File.WriteAllText(harness.ConfigPath, validHandEdit);
        harness.Watcher.RaiseChanged();

        var save = harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);
        Assert.False(save.IsCompleted);

        harness.Time.Advance(harness.Options.DebounceDelay);
        AssertSucceeded(await save.WaitAsync(TimeSpan.FromSeconds(10)));

        // The hand edit survived: the save was built from it, not from the model before it.
        var written = ConfigParser.Parse(File.ReadAllText(harness.ConfigPath), "written");
        Assert.Equal("Jump (hand edit)", written.Hosts["jump"].DisplayName);
        Assert.True(written.Hosts.ContainsKey("new-host"));
    }

    [Fact]
    public async Task SaveHostAsync_WhileTheReloadIsBetweenReadRetries_WaitsForTheRetries()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        File.WriteAllText(harness.ConfigPath, HandEditedInvalid);
        harness.Reader.EnqueueResult(string.Empty); // an editor's truncate-then-write, seen mid-save
        harness.Watcher.RaiseChanged();
        harness.Time.Advance(harness.Options.DebounceDelay);

        var save = harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);
        Assert.False(save.IsCompleted, "the empty read is not an outcome; the retry is still to come");

        harness.Time.Advance(harness.Options.ReadRetryDelay);
        var result = await save.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(result.Succeeded);
        Assert.Contains("Nothing was saved.", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SaveHostAsync_RightAfterBosunsOwnWrite_WaitsOutTheWatchersEchoThenSucceeds()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        AssertSucceeded(await harness.Writer.SaveHostAsync(ValidNewHost("first", "P:"), HostSaveMode.Add));

        // The watcher reports Bosun's own write; the store reads back exactly what it adopted.
        harness.Watcher.RaiseChanged();

        var second = harness.Writer.SaveHostAsync(ValidNewHost("second", "Q:") with { DisplayName = "Second Host" }, HostSaveMode.Add);
        Assert.False(second.IsCompleted);

        harness.Time.Advance(harness.Options.DebounceDelay);
        AssertSucceeded(await second.WaitAsync(TimeSpan.FromSeconds(10)));

        var written = ConfigParser.Parse(File.ReadAllText(harness.ConfigPath), "written");
        Assert.True(written.Hosts.ContainsKey("first"));
        Assert.True(written.Hosts.ContainsKey("second"));
    }

    [Fact]
    public async Task ADisposedStoreDoesNotLeaveASaveWaiting()
    {
        var harness = Harness.WithTwoHosts(_tempDirectory);
        harness.Watcher.RaiseChanged(); // a reload that will now never run

        var save = harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);
        Assert.False(save.IsCompleted);

        harness.Dispose();

        // Released rather than hung. (Whether it then writes is not this test's business.)
        await save.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // -- bs-0vp: never write over settings Bosun does not recognise -------------------------------

    /// <summary>A misspelt key (<c>drve</c>) and a table of a newer Bosun, in an otherwise valid file. Loads fine;
    /// a rewrite from the model would delete both.</summary>
    private static readonly string WithUnknownKeys =
        ValidTwoHostToml.Replace("drive                = \"N:\"", "drive                = \"N:\"\n  drve                 = \"X:\"", StringComparison.Ordinal)
        + "\n\n[from_a_newer_bosun]\nsetting = 1\nother = 2\n";

    [Fact]
    public async Task SaveHostAsync_WhileTheLoadedFileHasUnknownKeys_RefusesWritesNothingAndMakesNoBackup()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory, initialToml: WithUnknownKeys);
        var before = File.ReadAllBytes(harness.ConfigPath);
        var filesBefore = FilesIn(_tempDirectory);

        var result = await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

        Assert.False(result.Succeeded);
        Assert.Empty(result.ValidationErrors);
        Assert.Equal(before, File.ReadAllBytes(harness.ConfigPath));
        Assert.Equal(filesBefore, FilesIn(_tempDirectory));
        Assert.False(harness.Store.Current.Hosts.ContainsKey("new-host"));
        Assert.Empty(harness.WriterTime.Delays);
    }

    [Fact]
    public async Task SaveHostAsync_WhileTheLoadedFileHasUnknownKeys_TheMessageSaysWhatWasFoundAndWhatToDo()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory, initialToml: WithUnknownKeys);

        var result = await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

        var lines = WithUnknownKeys.Split('\n').ToList();
        var lineOfDrve = lines.FindIndex(l => l.Contains("drve", StringComparison.Ordinal)) + 1;
        var lineOfTable = lines.FindIndex(l => l.Contains("[from_a_newer_bosun]", StringComparison.Ordinal)) + 1;
        Assert.Equal(
            $"Nothing was saved. '{harness.ConfigPath}' has settings Bosun does not recognise: " +
            $"hosts.nas.mount.drve (line {lineOfDrve}), from_a_newer_bosun (line {lineOfTable}). " +
            "Saving from here would delete them. Fix or remove them in the file, then save again.",
            result.Error);
    }

    [Fact]
    public async Task DeleteHostAsync_WhileTheLoadedFileHasUnknownKeys_RefusesAndWritesNothing()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory, initialToml: WithUnknownKeys);
        var before = File.ReadAllBytes(harness.ConfigPath);
        var filesBefore = FilesIn(_tempDirectory);

        var result = await harness.Writer.DeleteHostAsync("jump");

        Assert.False(result.Succeeded);
        Assert.Contains("has settings Bosun does not recognise", result.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(harness.ConfigPath));
        Assert.Equal(filesBefore, FilesIn(_tempDirectory));
        Assert.True(harness.Store.Current.Hosts.ContainsKey("jump"));
    }

    [Fact]
    public async Task AHandEditThatAddsAnUnknownKey_StopsSavesOnceItHasReloaded()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        HandEdit(harness, WithUnknownKeys);
        var before = File.ReadAllBytes(harness.ConfigPath);

        var result = await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

        Assert.False(result.Succeeded);
        Assert.Contains("hosts.nas.mount.drve", result.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(harness.ConfigPath));
    }

    [Fact]
    public async Task SaveHostAsync_WhileAHandEditThatAddsAnUnknownKeyIsStillBeingReloaded_WaitsThenRefuses()
    {
        // The race: Current and the unknown-key list both still describe the file BEFORE the edit. A save
        // arriving now must wait for the reload's outcome, not build a rewrite that deletes the new key.
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        File.WriteAllText(harness.ConfigPath, WithUnknownKeys);
        harness.Watcher.RaiseChanged(); // seen; the debounce timer has not fired
        var before = File.ReadAllBytes(harness.ConfigPath);

        var save = harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

        Assert.False(save.IsCompleted, "the save must wait for the reload's outcome, not run on the stale answer");
        Assert.Equal(before, File.ReadAllBytes(harness.ConfigPath));

        harness.Time.Advance(harness.Options.DebounceDelay);
        var result = await save.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(result.Succeeded);
        Assert.Contains("has settings Bosun does not recognise", result.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(harness.ConfigPath));
    }

    [Fact]
    public async Task SavesWorkAgain_OnceTheUnknownKeysAreRemovedFromTheFile()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory, initialToml: WithUnknownKeys);
        Assert.False((await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add)).Succeeded);

        HandEdit(harness, ValidTwoHostToml);

        AssertSucceeded(await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add));
        Assert.True(ConfigParser.Parse(File.ReadAllText(harness.ConfigPath), "written").Hosts.ContainsKey("new-host"));
    }

    [Fact]
    public async Task AFailedReloadIsReportedInPreferenceToUnknownKeys()
    {
        // Loaded file had an unknown key, then a hand edit broke it. Current is the older file, so its unknown
        // keys are not the file's: the message must be about the failed edit.
        using var harness = Harness.WithTwoHosts(_tempDirectory, initialToml: WithUnknownKeys);
        HandEdit(harness, HandEditedMalformed);

        var result = await harness.Writer.SaveHostAsync(ValidNewHost(), HostSaveMode.Add);

        Assert.Contains("errors from its last edit", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("does not recognise", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileBosunWroteHasNoUnknownKeys_SoTheNextSaveIsNotRefused()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        AssertSucceeded(await harness.Writer.SaveHostAsync(ValidNewHost("first", "P:"), HostSaveMode.Add));

        Assert.Empty(harness.Store.UnknownKeys);
        Assert.Empty(UnknownConfigKeyFinder.Find(File.ReadAllText(harness.ConfigPath)));
        AssertSucceeded(await harness.Writer.SaveHostAsync(ValidNewHost("second", "Q:") with { DisplayName = "Second Host" }, HostSaveMode.Add));
    }

    // -- add versus update (bs-2yxh) -------------------------------------------------------------

    [Fact]
    public async Task SaveHostAsync_AddWithAKeyThatAlreadyExists_IsRefusedWithADuplicateKeyErrorAndTheFileIsUnchanged()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        var before = File.ReadAllBytes(harness.ConfigPath);
        var originalNas = harness.Store.Current.Hosts["nas"];

        var result = await harness.Writer.SaveHostAsync(
            ValidNewHost("nas") with { Hostname = "another-machine.example.internal" }, HostSaveMode.Add);

        Assert.False(result.Succeeded);
        var error = Assert.Single(result.ValidationErrors);
        Assert.Equal("duplicate-host-key", error.Rule);
        Assert.StartsWith("hosts.nas:", error.Message);
        Assert.Equal(before, File.ReadAllBytes(harness.ConfigPath));
        Assert.Same(originalNas, harness.Store.Current.Hosts["nas"]);
        Assert.Equal(2, harness.Store.Current.Hosts.Count);
        Assert.Equal(["hosts.toml"], Directory.GetFiles(_tempDirectory).Select(Path.GetFileName));
    }

    [Fact]
    public async Task SaveHostAsync_AddThatWasRefusedAsADuplicate_FiresNoConfigChanged()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        var changes = 0;
        harness.Store.ConfigChanged += (_, _) => changes++;

        await harness.Writer.SaveHostAsync(ValidNewHost("jump", "Q:"), HostSaveMode.Add);

        Assert.Equal(0, changes);
    }

    [Fact]
    public async Task SaveHostAsync_AddOfAKeyAnEarlierAddJustCreated_IsRefused()
    {
        // The caller checked "is this key free?" before the first save landed; the writer decides
        // again against what is current now.
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        AssertSucceeded(await harness.Writer.SaveHostAsync(ValidNewHost("nas2", "P:"), HostSaveMode.Add));
        var afterFirst = File.ReadAllBytes(harness.ConfigPath);

        var second = await harness.Writer.SaveHostAsync(
            ValidNewHost("nas2", "Q:") with { Hostname = "second.example.internal" }, HostSaveMode.Add);

        Assert.False(second.Succeeded);
        Assert.Equal("duplicate-host-key", Assert.Single(second.ValidationErrors).Rule);
        Assert.Equal(afterFirst, File.ReadAllBytes(harness.ConfigPath));
        Assert.Equal("new-host.example.internal", harness.Store.Current.Hosts["nas2"].Hostname);
    }

    [Fact]
    public async Task SaveHostAsync_TwoAddsRacingForOneKey_ExactlyOneWinsAndTheOtherIsRefused()
    {
        // Holds the first save inside its validation, after it has read the configuration and passed
        // its duplicate check, then starts the second save for the same key. Without the writer's lock
        // the second also passes the check against a configuration that does not yet contain the key,
        // and the later rename silently replaces the earlier host.
        using var firstIsValidating = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        var calls = 0;
        bool HoldTheFirstValidation(string _)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                firstIsValidating.Set();
                releaseFirst.Wait();
            }

            return true;
        }

        using var harness = Harness.WithTwoHosts(_tempDirectory, HoldTheFirstValidation);

        var first = Task.Run(() => harness.Writer.SaveHostAsync(
            ValidNewHost("nas2", "P:") with { Hostname = "first.example.internal" }, HostSaveMode.Add));
        Assert.True(firstIsValidating.Wait(TimeSpan.FromSeconds(30)), "the first save never reached validation");

        // Called inline: by the time it returns it has either passed its check (no lock) or is queued
        // behind the first save (lock). Either way the outcome below no longer depends on timing.
        var second = harness.Writer.SaveHostAsync(
            ValidNewHost("nas2", "Q:") with { Hostname = "second.example.internal" }, HostSaveMode.Add);
        releaseFirst.Set();

        var results = await Task.WhenAll(first, second);

        Assert.Single(results, r => r.Succeeded);
        var loser = Assert.Single(results, r => !r.Succeeded);
        Assert.Equal("duplicate-host-key", Assert.Single(loser.ValidationErrors).Rule);
        Assert.True(results[0].Succeeded, "the save that was already running should be the one that wins");

        var onDisk = ConfigParser.Parse(File.ReadAllText(harness.ConfigPath), "written");
        Assert.Equal("first.example.internal", onDisk.Hosts["nas2"].Hostname);
        Assert.Equal(3, onDisk.Hosts.Count);
    }

    [Fact]
    public async Task SaveHostAsync_AddWhoseKeyDiffersOnlyByCase_IsAllowedBecauseKeysAreCaseSensitive()
    {
        // Pins the matching rule: the loader's dictionary and HostKeyPromptWindow compare ordinally,
        // so the writer must not be stricter or looser than they are.
        using var harness = Harness.WithTwoHosts(_tempDirectory);

        var result = await harness.Writer.SaveHostAsync(ValidNewHost("NAS"), HostSaveMode.Add);

        AssertSucceeded(result);
        Assert.True(harness.Store.Current.Hosts.ContainsKey("NAS"));
        Assert.True(harness.Store.Current.Hosts.ContainsKey("nas"));
    }

    [Fact]
    public async Task SaveHostAsync_UpdateOfAnExistingKey_StillReplacesIt()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);

        var result = await harness.Writer.SaveHostAsync(
            harness.Store.Current.Hosts["jump"] with { DisplayName = "Jump renamed" }, HostSaveMode.Update);

        AssertSucceeded(result);
        Assert.Equal("Jump renamed", ConfigParser.Parse(File.ReadAllText(harness.ConfigPath), "written").Hosts["jump"].DisplayName);
    }

    [Fact]
    public async Task SaveHostAsync_UpdateOfAKeyThatVanishedMeanwhile_WritesTheHostAsBefore()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);

        var result = await harness.Writer.SaveHostAsync(ValidNewHost("never-existed"), HostSaveMode.Update);

        AssertSucceeded(result);
        Assert.True(harness.Store.Current.Hosts.ContainsKey("never-existed"));
    }

    [Fact]
    public async Task SaveHostAsync_ModeThatIsNeitherAddNorUpdate_IsRejectedAndNothingIsWritten()
    {
        using var harness = Harness.WithTwoHosts(_tempDirectory);
        var before = File.ReadAllBytes(harness.ConfigPath);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            harness.Writer.SaveHostAsync(ValidNewHost(), (HostSaveMode)99));

        Assert.Equal(before, File.ReadAllBytes(harness.ConfigPath));
    }

    private sealed class Harness : IDisposable
    {
        public required HostConfigStore Store { get; init; }
        public required HostConfigWriter Writer { get; init; }
        public required FakeConfigFileReader Reader { get; init; }
        public required FakeConfigFileWatcher Watcher { get; init; }
        public required FakeTimeProvider Time { get; init; }
        public required RecordingDelayTimeProvider WriterTime { get; init; }
        public required HostConfigStoreOptions Options { get; init; }
        public required string ConfigPath { get; init; }

        // identityFileExists governs only the WRITER's validation of a NEW/EDITED host -- the
        // store's own initial Load always uses AlwaysExists so the two pre-seeded fixture hosts
        // (whose identity_file is a placeholder path) load cleanly regardless of what a given
        // test wants the writer to see.
        public static Harness WithTwoHosts(
            string tempDirectory, Func<string, bool>? identityFileExists = null, string initialToml = ValidTwoHostToml)
        {
            Directory.CreateDirectory(tempDirectory);
            var configPath = Path.Combine(tempDirectory, "hosts.toml");
            File.WriteAllText(configPath, initialToml);

            // The store's reads come from the real temp file, the same one the writer replaces, so
            // "what is on disk" means one thing (bs-425x: the writer now compares the disk with what the
            // store loaded). Tests change the disk by writing the file, as an editor would.
            var reader = new FakeConfigFileReader { Content = initialToml, Source = () => File.ReadAllText(configPath) };
            var watcher = new FakeConfigFileWatcher();
            var time = new FakeTimeProvider();
            var options = new HostConfigStoreOptions();

            var store = HostConfigStore.Load("hosts.toml", reader, watcher, time, AlwaysExists, options);
            var writerTime = new RecordingDelayTimeProvider();
            var writer = new HostConfigWriter(configPath, store, identityFileExists ?? AlwaysExists, writerTime);

            return new Harness
            {
                Store = store,
                Writer = writer,
                Reader = reader,
                Watcher = watcher,
                Time = time,
                WriterTime = writerTime,
                Options = options,
                ConfigPath = configPath,
            };
        }

        public void Dispose() => Store.Dispose();
    }
}
