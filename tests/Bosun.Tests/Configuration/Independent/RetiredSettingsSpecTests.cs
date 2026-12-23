using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bosun.Configuration;
using Bosun.Health;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.Supervisor.Support;
using Microsoft.Extensions.Logging;

namespace Bosun.Tests.Configuration.Independent;

/// <summary>
/// bs-t1u3 and bs-06jr, written from the specification and not from the change. Two settings that did nothing,
/// <c>global.start_with_windows</c> and <c>hosts.&lt;key&gt;.probe.deep_probe</c>, were removed. A file that
/// still has them must behave exactly like the same file without those lines, and every other key Bosun does
/// not know must still be reported and still block a save.
/// </summary>
/// <remarks>
/// Most tests here compare two saves: one of a file with the retired settings, one of its twin without them.
/// Real store, writer and parser over a temp file; fake watcher and clock. Nothing reaches a real
/// <c>hosts.toml</c>. <c>RetiredConfigKeysTests</c> has the plain cases of each value type and spelling; they
/// are not repeated here.
/// </remarks>
public sealed class RetiredSettingsSpecTests : IDisposable
{
    private const string GlobalTable = """
        [global]
        rclone_rc_port = 5599
        backoff_seconds = [3, 9, 27]
        mounted_deep_probe_interval_seconds = 120
        #@global
        """;

    private const string NasProbeTable = """
        [hosts.nas.probe]
        interval_seconds = 45
        #@nas.probe
        """;

    /// <summary>Uses every table and a non-default value for most keys, so that a save which loses something
    /// shows it. The <c>#@</c> comments mark where a test adds lines; a comment never survives a save.</summary>
    private static readonly string Base = Lf($$"""
        #@top
        {{GlobalTable}}

        [claude_sessions]
        enabled = true

        [remote_sessions]
        enabled = false
        development_area = "%USERPROFILE%\\Development"
        listen_port = 47900
        #@remote_sessions

        [hosts.nas]
        display_name  = "NAS"
        hostname      = "nas.example.internal"
        port          = 2222
        user          = "someuser"
        identity_file = "~/.ssh/id_example"
        #@nas

        [hosts.nas.mount]
        mode                 = "on-demand"
        drive                = "N:"
        remote_path          = "/volume1/share"
        vfs_cache_mode       = "full"
        network_mode         = true
        idle_unmount_seconds = 900
        #@nas.mount

        [hosts.nas.session]
        autostart    = true
        reconnect    = false
        tmux         = true
        tmux_session = "main"
        tab_color    = "#2D5F3F"
        color_scheme = "Campbell"

        {{NasProbeTable}}
        #@nas.tail

        [hosts.jump]
        display_name  = "Jump"
        hostname      = "jump.example.com"
        port          = 22
        user          = "someuser"
        identity_file = "~/.ssh/id_example"

        [hosts.jump.mount]
        mode = "none"

        [hosts.jump.probe]
        interval_seconds = 0
        #@jump.probe

        #@tail
        """);

    private static readonly string BothRetired =
        With(Base, "#@global", "start_with_windows = true", "#@nas.probe", "deep_probe = true", "#@jump.probe", "deep_probe = false");

    private readonly List<ConfigChangeRig> _rigs = [];

    public void Dispose() => _rigs.ForEach(r => r.Dispose());

    private ConfigChangeRig Start(string text)
    {
        var rig = ConfigChangeRig.Start(text);
        _rigs.Add(rig);
        return rig;
    }

    private static string Lf(string text) => text.ReplaceLineEndings("\n");

    /// <summary>Replaces each marker (or any other text) with its replacement. Throws if a marker is not there
    /// exactly once, so a test can never silently run on the unchanged file.</summary>
    private static string With(string text, params string[] pairs)
    {
        for (var i = 0; i < pairs.Length; i += 2)
        {
            var old = Lf(pairs[i]);
            Assert.True(
                Regex.Count(text, Regex.Escape(old) + @"(?=\n|$)") == 1,
                $"the fixture does not have exactly one '{old}'");
            text = Regex.Replace(text, Regex.Escape(old) + @"(?=\n|$)", _ => Lf(pairs[i + 1]));
        }

        return text;
    }

    /// <summary>Everything in a config, as text two configs can be compared by.</summary>
    private static string Describe(BosunConfig config) => JsonSerializer.Serialize(new
    {
        config.Global,
        config.ClaudeSessions,
        config.RemoteSessions,
        Hosts = config.Hosts.OrderBy(h => h.Key, StringComparer.Ordinal).ToList(),
    });

    private static IEnumerable<string> UnknownPaths(ConfigChangeRig rig) => rig.Store.UnknownKeys.Select(k => k.Path);

    private static void AssertLoadedCleanly(ConfigChangeRig rig)
    {
        Assert.Empty(rig.Failures);
        Assert.Empty(rig.Store.UnknownKeys);
    }

    private static Task<HostConfigWriteResult> RenameAsync(ConfigChangeRig rig, string key) =>
        rig.Writer.SaveHostAsync(rig.Store.Current.Hosts[key] with { DisplayName = "Renamed" }, HostSaveMode.Update);

    /// <summary>Loads <paramref name="text"/>, renames its host <paramref name="key"/> as the host editor does,
    /// and returns the file that leaves on disk.</summary>
    private async Task<string> SavedFormOf(string text, string key = "nas")
    {
        var rig = Start(text);
        AssertLoadedCleanly(rig);
        ConfigChangeRig.AssertSucceeded(await RenameAsync(rig, key));
        return File.ReadAllText(rig.ConfigPath);
    }

    /// <summary>The whole promise about a save: what lands on disk is byte for byte what the file without the
    /// retired settings would have given, it still says everything the user had, and it has neither name.</summary>
    private async Task AssertSavesLike(string twin, string withRetired, string key = "nas")
    {
        var saved = await SavedFormOf(withRetired, key);

        Assert.Equal(await SavedFormOf(twin, key), saved);
        Assert.DoesNotContain("start_with_windows", saved, StringComparison.Ordinal);
        Assert.DoesNotContain("deep_probe", saved.Replace("mounted_deep_probe_interval_seconds", "", StringComparison.Ordinal), StringComparison.Ordinal);

        var original = ConfigParser.Parse(twin, "twin");
        var expected = original with
        {
            Hosts = original.Hosts.ToDictionary(h => h.Key, h => h.Key == key ? h.Value with { DisplayName = "Renamed" } : h.Value),
        };
        Assert.Equal(Describe(expected), Describe(ConfigParser.Parse(saved, "saved")));
    }

    // -- 1 and 2: any value, any spelling ----------------------------------------------------------------

    /// <summary>The ordinary values of each TOML type are in <c>RetiredConfigKeysTests</c>; these are the ones
    /// that could confuse a reader that works on lines or on names.</summary>
    public static TheoryData<string> AnyValue => new()
    {
        "true",
        "'''\n[hosts.fake]\ndeep_probe = 1\n'''",
        "[\n  { a = 1 },\n  { b = true },\n]",
        "1979-05-27T07:32:00",
        "{ interval_seconds = \"x\", nested = { deep_probe = true } }",
    };

    /// <summary>Bug: the retired key is still bound (as a boolean), or tolerated only for the types the old
    /// schema allowed, so a file with an odd value is refused at startup or by a save.</summary>
    [Theory]
    [MemberData(nameof(AnyValue))]
    public Task ARetiredKey_WithAnyValue_ChangesNothing(string value) =>
        AssertSavesLike(Base, With(
            Base,
            "#@global", "start_with_windows = " + value,
            "#@nas.probe", "deep_probe = " + value,
            "#@jump.probe", "deep_probe = " + value));

    public static TheoryData<string, string, string> OtherSpellings => new()
    {
        { "escaped", "#@nas.probe", "\"deep\\u005Fprobe\" = true" },
        { "global key only implied by a deeper table", "#@tail", "[global.start_with_windows.a.b]\nc = 1" },
        { "probe key only implied by a deeper table", "#@nas.tail", "[hosts.nas.probe.deep_probe.a.b]\nc = 1" },
        {
            "global as dotted root keys", GlobalTable,
            "global.start_with_windows = false\nglobal.rclone_rc_port = 5599\nglobal.backoff_seconds = [3, 9, 27]\nglobal.mounted_deep_probe_interval_seconds = 120"
        },
    };

    /// <summary>Bug: the retired keys are recognised by looking at lines, or only as a plain key under a plain
    /// header, so the same setting written another way is reported or stops the file loading.</summary>
    [Theory]
    [MemberData(nameof(OtherSpellings))]
    public Task ARetiredKey_InAnyTomlSpelling_ChangesNothing(string spelling, string marker, string text)
    {
        _ = spelling;
        return AssertSavesLike(Base, With(Base, marker, text));
    }

    /// <summary>The probe table itself written another way. Bug as above, one level up.</summary>
    [Theory]
    [InlineData("probe = { deep_probe = true, interval_seconds = 45 }")]
    [InlineData("probe.interval_seconds = 45\nprobe.deep_probe = false")]
    public Task DeepProbe_InAProbeTableWrittenInsideTheHost_ChangesNothing(string probe) =>
        AssertSavesLike(Base, With(Base, NasProbeTable, "", "#@nas", probe));

    /// <summary>Bug: the retired path is matched with a pattern that expects a bare host key, or one that
    /// reads the host's own name as part of the path.</summary>
    [Theory]
    [InlineData("\"my host\"")]
    [InlineData("deep_probe")]
    [InlineData("start_with_windows")]
    [InlineData("probe")]
    [InlineData("global")]
    [InlineData("hosts")]
    public async Task DeepProbe_IsRetiredWhateverTheHostIsCalled_AndTheHostSurvives(string key)
    {
        var twin = Base + "\n" + Lf($"""
            [hosts.{key}]
            display_name  = "deep_probe = true"
            hostname      = "odd.example.com"
            port          = 22
            user          = "someuser"
            identity_file = "~/.ssh/id_example"
            [hosts.{key}.mount]
            mode = "none"
            [hosts.{key}.session]
            tmux = true
            tmux_session = "start_with_windows"
            [hosts.{key}.probe]
            interval_seconds = 7
            """);

        var saved = await SavedFormOf(twin + "\ndeep_probe = true\n");

        Assert.Equal(await SavedFormOf(twin), saved);
        var host = ConfigParser.Parse(saved, "saved").Hosts[key.Trim('"')];
        Assert.Equal("deep_probe = true", host.DisplayName);
        Assert.Equal("start_with_windows", host.Session.TmuxSession);
        Assert.Equal(7, host.Probe.IntervalSeconds);
    }

    /// <summary>Bug: only one of the editor's three operations was fixed, or the editor writes the retired
    /// settings back for hosts it did not touch.</summary>
    [Theory]
    [InlineData("add")]
    [InlineData("update the other host")]
    [InlineData("delete")]
    public async Task EveryHostEditorOperation_WorksOnAFileWithBothKeys_AndDropsThem(string operation)
    {
        async Task<string> RunOn(string text)
        {
            var rig = Start(text);
            ConfigChangeRig.AssertSucceeded(operation switch
            {
                "add" => await rig.Writer.SaveHostAsync(ConfigChangeRig.Host("extra", "X:"), HostSaveMode.Add),
                "delete" => await rig.Writer.DeleteHostAsync("jump"),
                _ => await RenameAsync(rig, "jump"),
            });
            return File.ReadAllText(rig.ConfigPath);
        }

        var saved = await RunOn(BothRetired);

        Assert.Equal(await RunOn(Base), saved);
        Assert.DoesNotContain("start_with_windows", saved, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?m)^\s*deep_probe", saved);
    }

    // -- 1: reload while running -------------------------------------------------------------------------

    /// <summary>Bug: the retired keys pass at startup but not on a reload, or a reload with them drops the rest
    /// of the user's edit.</summary>
    [Fact]
    public async Task AReloadThatAddsTheRetiredKeysAndARealEdit_AppliesTheEdit_AndTheFileCanStillBeSaved()
    {
        var rig = Start(Base);
        var edited = With(BothRetired, "port          = 2222", "port          = 2022");

        File.WriteAllText(rig.ConfigPath, edited);
        rig.RaiseAndReload();

        AssertLoadedCleanly(rig);
        Assert.Equal(2022, rig.Store.Current.Hosts["nas"].Port);
        ConfigChangeRig.AssertSucceeded(await RenameAsync(rig, "nas"));
        Assert.Equal(await SavedFormOf(With(Base, "port          = 2222", "port          = 2022")), File.ReadAllText(rig.ConfigPath));
    }

    /// <summary>Bug: a reload is compared by text, and the config it yields is not the same one: a consumer
    /// would then see a change where there is none.</summary>
    [Fact]
    public void AReloadThatOnlyChangesOrRemovesRetiredKeys_GivesTheSameConfiguration()
    {
        var rig = Start(BothRetired);
        var before = Describe(rig.Store.Current);

        foreach (var text in new[] { With(BothRetired, "deep_probe = true", "deep_probe = \"x\""), Base, BothRetired })
        {
            File.WriteAllText(rig.ConfigPath, text);
            rig.RaiseAndReload();

            AssertLoadedCleanly(rig);
            Assert.Equal(before, Describe(rig.Store.Current));
        }
    }

    /// <summary>Bug: the store tolerates the keys but the user is still told about them.</summary>
    [Fact]
    public void RetiredKeys_CauseNoHealthIssueAndNoWarning_AtStartupOrOnReload()
    {
        var rig = Start(BothRetired);
        using var health = new AppHealthService(new FakeTimeProvider());
        var log = new CapturingLogger<ConfigReloadHealthReporter>();
        using var reporter = new ConfigReloadHealthReporter(rig.Store, health, log);

        File.WriteAllText(rig.ConfigPath, With(BothRetired, "deep_probe = true", "deep_probe = 3"));
        rig.RaiseAndReload();

        Assert.DoesNotContain(health.Current.Issues, i => i.Code.StartsWith("config.", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Entries, e => e.Level >= LogLevel.Warning);
    }

    // -- 3: everything else is still unknown -------------------------------------------------------------

    public static TheoryData<string, string, string> StillUnknown => new()
    {
        // The two names in another table. (More of these are in RetiredConfigKeysTests, on the finder alone.)
        { "#@global", "probe.deep_probe = true", "global.probe" },
        { "#@remote_sessions", "deep_probe = true", "remote_sessions.deep_probe" },
        { "#@nas", "deep_probe = true", "hosts.nas.deep_probe" },
        { "#@nas", "start_with_windows = true", "hosts.nas.start_with_windows" },
        { "#@nas.mount", "deep_probe = true", "hosts.nas.mount.deep_probe" },
        { "#@tail", "[probe]\ndeep_probe = true", "probe" },
        { "#@nas.tail", "[hosts.nas.probe.probe]\ndeep_probe = true", "hosts.nas.probe.probe" },
        { "#@tail", "[hosts.nas.global]\nstart_with_windows = true", "hosts.nas.global" },

        // Another letter case.
        { "#@global", "START_WITH_WINDOWS = true", "global.START_WITH_WINDOWS" },
        { "#@tail", "[Global]\nstart_with_windows = true", "Global" },
        { "#@tail", "[hosts.nas.Probe]\ndeep_probe = true", "hosts.nas.Probe" },

        // Misspelt.
        { "#@global", "start-with-windows = true", "global.start-with-windows" },
        { "#@global", "start_with_windows_ = true", "global.start_with_windows_" },
        { "#@nas.probe", "deepprobe = true", "hosts.nas.probe.deepprobe" },
        { "#@nas.probe", "deep_probes = true", "hosts.nas.probe.deep_probes" },
        { "#@nas.probe", "\"deep_probe \" = true", "hosts.nas.probe.\"deep_probe \"" },

        // One quoted key that only looks like the retired path once the segments are joined with dots.
        { "#@top", "\"global.start_with_windows\" = true", "\"global.start_with_windows\"" },
        { "#@top", "\"hosts.nas.probe.deep_probe\" = true", "\"hosts.nas.probe.deep_probe\"" },
        { "#@nas", "\"probe.deep_probe\" = true", "hosts.nas.\"probe.deep_probe\"" },

        // Nothing to do with either name.
        { "#@global", "rclone_port = 1", "global.rclone_port" },
        { "#@nas.probe", "interval_second = 5", "hosts.nas.probe.interval_second" },
    };

    /// <summary>Bug: the retired names are ignored by name rather than by exact place, or finding a retired key
    /// ends the search. The save would then delete a setting the user meant to have.</summary>
    [Theory]
    [MemberData(nameof(StillUnknown))]
    public async Task AnyOtherUnknownKey_BesideTheRetiredOnes_IsTheOnlyOneReported_AndBlocksTheSave(
        string marker, string text, string path)
    {
        // The unknown key both follows and precedes a retired one where they share a table.
        var file = With(Base, marker, marker switch
        {
            "#@global" => $"start_with_windows = true\n{text}\n#@global",
            "#@nas.probe" => $"{text}\ndeep_probe = true\n#@nas.probe",
            _ => $"{text}\n{marker}",
        });
        file = marker == "#@global" ? file : With(file, "#@global", "start_with_windows = true");
        file = marker == "#@nas.probe" ? file : With(file, "#@nas.probe", "deep_probe = true");
        file = With(file, "#@jump.probe", "deep_probe = false");
        var rig = Start(file);

        Assert.Equal([path], UnknownPaths(rig));

        foreach (var result in new[] { await RenameAsync(rig, "nas"), await rig.Writer.DeleteHostAsync("jump") })
        {
            rig.AssertRefusedClearly(result);
            Assert.Contains(path, result.Error, StringComparison.Ordinal);
        }

        Assert.Equal(file, File.ReadAllText(rig.ConfigPath));
        Assert.Null(rig.BackupBytes);
        Assert.Empty(rig.Strays);
    }

    /// <summary>Bug: the retired keys hide the block, or the block outlives the typo it was for because the
    /// retired keys are still in the file.</summary>
    [Fact]
    public async Task FixingTheTypo_UnblocksTheSave_WithTheRetiredKeysStillInTheFile()
    {
        var rig = Start(With(BothRetired, "deep_probe = true", "deep_probe = true\ndeep_prob = true"));
        rig.AssertRefusedClearly(await RenameAsync(rig, "nas"));

        File.WriteAllText(rig.ConfigPath, BothRetired);
        rig.RaiseAndReload();

        AssertLoadedCleanly(rig);
        ConfigChangeRig.AssertSucceeded(await RenameAsync(rig, "nas"));
    }

    // -- 4: the probe table and its interval are still required ------------------------------------------

    /// <summary>Bug: with its only optional key gone the probe table became optional too, or a retired key
    /// counts as "the table is there" and the interval gets a silent default. A probe cadence nobody chose is
    /// a safety setting nobody chose (ADR-011).</summary>
    [Theory]
    [InlineData("")]
    [InlineData("[hosts.nas.probe]")]
    [InlineData("[hosts.nas.probe]\ndeep_probe = true")]
    [InlineData("[hosts.nas.probe]\ndeep_probe = 45")]
    [InlineData("[hosts.nas.probe.deep_probe]\ninterval_seconds = 45")]
    public void AHostWithNoProbeInterval_IsRejected_AtStartupAndOnReload(string probeTable)
    {
        var text = With(Base, NasProbeTable, probeTable);

        var error = Assert.Throws<ConfigParseException>(() => Start(text));
        Assert.Contains("hosts.nas.probe", error.Message, StringComparison.Ordinal);

        var rig = Start(BothRetired);
        var before = Describe(rig.Store.Current);
        File.WriteAllText(rig.ConfigPath, text);
        rig.RaiseAndReload();

        Assert.Contains("hosts.nas.probe", string.Join("\n", Assert.Single(rig.Failures).Errors), StringComparison.Ordinal);
        Assert.Equal(before, Describe(rig.Store.Current));
    }

    // -- realistic files ---------------------------------------------------------------------------------

    private static string WithoutRetiredLines(string text)
    {
        var lines = text.Split('\n');
        var kept = lines.Where(l => !Regex.IsMatch(l, @"^\s*(start_with_windows|deep_probe)\s*=")).ToArray();
        Assert.True(kept.Length < lines.Length, "the old file has no retired setting; the fixture is wrong");
        return string.Join('\n', kept);
    }

    /// <summary>Bug: the example the repository shipped no longer loads, or saving it loses one of its
    /// settings. People's own files began as this one.</summary>
    [Fact]
    public async Task TheOldExampleFile_LoadsAndSaves_LosingNothingButTheRetiredLines()
    {
        var example = HostsTomlFilesBeforeRetirement.Example;
        await AssertSavesLike(WithoutRetiredLines(example), example, "example-nas");

        // Spot checks against the text itself, so a fault shared by both saves cannot hide.
        var saved = ConfigParser.Parse(await SavedFormOf(example, "example-nas"), "saved");
        Assert.Equal(["example-jump", "example-nas", "example-remote"], saved.Hosts.Keys.Order(StringComparer.Ordinal));
        Assert.Equal([5, 15, 30, 60, 300], saved.Global.BackoffSeconds);
        Assert.Equal(3, saved.Global.SuspendUnmountTimeoutSeconds);
        Assert.Equal(300, saved.Global.MountedDeepProbeIntervalSeconds);
        Assert.Equal(60, saved.Hosts["example-nas"].Probe.IntervalSeconds);
        Assert.Equal(MountMode.Persistent, saved.Hosts["example-nas"].Mount.Mode);
        Assert.Equal(900, saved.Hosts["example-remote"].Mount.IdleUnmountSeconds);
        Assert.Equal(0, saved.Hosts["example-remote"].Probe.IntervalSeconds);
        Assert.True(saved.Hosts["example-jump"].Session.Autostart);
    }

    /// <summary>Bug: a user who never edited the file Bosun gave them cannot add their first host.</summary>
    [Fact]
    public async Task TheOldFirstRunTemplate_TakesItsFirstHostFromTheEditor()
    {
        async Task<string> AddTo(string text)
        {
            var rig = Start(text);
            AssertLoadedCleanly(rig);
            Assert.Empty(rig.Store.Current.Hosts);
            ConfigChangeRig.AssertSucceeded(await rig.Writer.SaveHostAsync(ConfigChangeRig.Host("first", "F:"), HostSaveMode.Add));
            return File.ReadAllText(rig.ConfigPath);
        }

        var template = HostsTomlFilesBeforeRetirement.FirstRunTemplate;
        var saved = await AddTo(template);

        Assert.Equal(await AddTo(WithoutRetiredLines(template)), saved);
        Assert.DoesNotContain("start_with_windows", saved, StringComparison.Ordinal);
        Assert.Equal(["first"], ConfigParser.Parse(saved, "saved").Hosts.Keys);
    }

    /// <summary>The template told the user to uncomment its host block. Bug as above, for the user who did.</summary>
    [Fact]
    public async Task TheOldFirstRunTemplate_WithItsHostUncommented_LoadsAndSaves()
    {
        var template = HostsTomlFilesBeforeRetirement.FirstRunTemplate;
        var split = template.IndexOf("# [hosts.example-nas]", StringComparison.Ordinal);
        var used = template[..split] + Regex.Replace(template[split..], "(?m)^# ?", "");
        Assert.Contains("\n  deep_probe       = true", used, StringComparison.Ordinal);

        await AssertSavesLike(WithoutRetiredLines(used), used, "example-nas");
    }

    /// <summary>Bug: the retired keys are recognised only with LF line ends and no byte order mark. Notepad
    /// writes neither.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheOldExampleFile_SavedByAWindowsEditor_LoadsAndSaves(bool byteOrderMark)
    {
        var text = HostsTomlFilesBeforeRetirement.Example.ReplaceLineEndings("\r\n");
        var encoding = new UTF8Encoding(byteOrderMark);
        var rig = ConfigChangeRig.Start([.. encoding.GetPreamble(), .. encoding.GetBytes(text)]);
        _rigs.Add(rig);

        AssertLoadedCleanly(rig);
        ConfigChangeRig.AssertSucceeded(await RenameAsync(rig, "example-nas"));
        Assert.Equal(
            Lf(await SavedFormOf(HostsTomlFilesBeforeRetirement.Example, "example-nas")),
            Lf(File.ReadAllText(rig.ConfigPath)));
    }
}
