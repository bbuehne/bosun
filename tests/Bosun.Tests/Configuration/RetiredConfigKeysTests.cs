using Bosun.Configuration;
using Bosun.Health;
using Bosun.Tests.Configuration.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bosun.Tests.Configuration;

/// <summary>
/// Settings Bosun used to have and no longer does (bs-t1u3, bs-06jr; docs/CONFIG-SCHEMA.md "Unknown tables and
/// keys"). An earlier Bosun wrote them into every file it saved, so such a file must go on loading
/// without a warning and must not block a save, whatever the setting holds; the save leaves it out.
/// Everything else Bosun does not know is still reported, including the same name in another table.
/// </summary>
public sealed class RetiredConfigKeysTests : IDisposable
{
    private static readonly Func<string, bool> AlwaysExists = _ => true;

    private const string GlobalTable = """
        [global]
        rclone_rc_port          = 5599
        failures_before_unmount = 4
        """;

    private const string HostTables = """
        [hosts.nas]
        display_name  = "NAS"
        hostname      = "nas.example.internal"
        port          = 22
        user          = "someuser"
        identity_file = "~/.ssh/id_ed25519"

        [hosts.nas.mount]
        mode        = "persistent"
        drive       = "N:"
        remote_path = "/volume1/share"
        """;

    private const string ProbeTable = """
        [hosts.nas.probe]
        interval_seconds = 45
        """;

    private static readonly string Clean = TomlFile();

    private readonly string _tempDirectory =
        Path.Combine(Path.GetTempPath(), "bosun-tests", "retired-keys", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    /// <summary>A valid file, with <paramref name="inGlobal"/> and <paramref name="inProbe"/> added at the
    /// end of <c>[global]</c> and <c>[hosts.nas.probe]</c>.</summary>
    private static string TomlFile(string inGlobal = "", string inProbe = "") =>
        string.Join('\n', GlobalTable, inGlobal, HostTables, ProbeTable, inProbe, "")
            .Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>Each retired key, as the file it was valid in with <paramref name="lines"/> in its table.
    /// <c>KEY</c> stands for the key's name and <c>TABLE</c> for its table's path.</summary>
    private static string FileWithRetired(string key, string lines) => key switch
    {
        "start_with_windows" => TomlFile(inGlobal: Fill(lines, key, "global")),
        "deep_probe" => TomlFile(inProbe: Fill(lines, key, "hosts.nas.probe")),
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, null),
    };

    private static string Fill(string lines, string key, string table) =>
        lines.Replace("KEY", key, StringComparison.Ordinal).Replace("TABLE", table, StringComparison.Ordinal);

    private static readonly string[] RetiredKeys = ["start_with_windows", "deep_probe"];

    /// <summary>One of every TOML type, and every way of spelling a table under the name.</summary>
    private static readonly string[] Spellings =
    [
        "KEY = true",
        "KEY = false",
        "KEY = 1",
        "KEY = 3.5",
        "KEY = nan",
        "KEY = \"yes\"",
        "KEY = \"\"",
        "KEY = '''\nseveral\nlines'''",
        "KEY = 2026-12-23T07:32:00Z",
        "KEY = 2026-12-23",
        "KEY = 07:32:00",
        "KEY = []",
        "KEY = [1, \"two\", [3]]",
        "KEY = [{ a = 1 }, { b = 2 }]",
        "KEY = {}",
        "KEY = { a = 1, b = { c = true } }",
        "\"KEY\" = true",
        "'KEY' = 0",
        "KEY.a = 1\nKEY.b.c = 2",
        "[TABLE.KEY]\na = 1\n[TABLE.KEY.b]\nc = 2",
        "[[TABLE.KEY]]\na = 1\n[[TABLE.KEY]]\na = 2",
    ];

    public static TheoryData<string, string> EverySpellingOfEveryRetiredKey()
    {
        var data = new TheoryData<string, string>();
        foreach (var key in RetiredKeys)
        {
            foreach (var spelling in Spellings)
            {
                data.Add(key, spelling);
            }
        }

        return data;
    }

    // -- loading --------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(EverySpellingOfEveryRetiredKey))]
    public void ARetiredKey_WithAnyValue_LoadsAsIfTheLineWereNotThere(string key, string spelling)
    {
        using var rig = Rig.Load(_tempDirectory, FileWithRetired(key, spelling));

        Assert.Empty(rig.Store.UnknownKeys);
        HostConfigTomlWriterTests.AssertConfigsEquivalent(ConfigParser.Parse(Clean), rig.Store.Current);
        Assert.True(rig.Health.Current.IsOk, string.Join("; ", rig.Health.Current.Issues.Select(i => i.Detail)));
    }

    [Theory]
    [MemberData(nameof(EverySpellingOfEveryRetiredKey))]
    public void ARetiredKey_AddedByAnEditWhileBosunRuns_ReloadsWithNoFailureAndNoIssue(string key, string spelling)
    {
        using var rig = Rig.Load(_tempDirectory, Clean);
        var failures = 0;
        rig.Store.ConfigReloadFailed += (_, _) => failures++;

        // The port changes too, so the assertion below proves this edit was adopted.
        rig.Edit(FileWithRetired(key, spelling).Replace("5599", "5600", StringComparison.Ordinal));

        Assert.Equal(5600, rig.Store.Current.Global.RcloneRcPort);
        Assert.Equal(0, failures);
        Assert.Empty(rig.Store.UnknownKeys);
        Assert.True(rig.Health.Current.IsOk);
    }

    [Fact]
    public void RetiredKeys_InsideInlineTables_AreNotReported()
    {
        const string toml = """
            global = { rclone_rc_port = 5599, start_with_windows = true }
            hosts = { nas = { display_name = "NAS", hostname = "nas.example.internal", port = 22, user = "u", identity_file = "k", mount = { mode = "none" }, probe = { interval_seconds = 45, deep_probe = "no" } } }
            """;

        Assert.Empty(UnknownConfigKeyFinder.Find(toml));
        Assert.Equal(5599, ConfigParser.Parse(toml).Global.RcloneRcPort);
        Assert.Equal(45, ConfigParser.Parse(toml).Hosts["nas"].Probe.IntervalSeconds);
    }

    /// <summary>What an earlier Bosun wrote for a host on every save: both keys, on every host.</summary>
    [Fact]
    public void AFileHoldingBothRetiredKeys_LoadsWithNothingReported()
    {
        using var rig = Rig.Load(_tempDirectory, TomlFile("start_with_windows = true", "deep_probe = false"));

        Assert.Empty(rig.Store.UnknownKeys);
        Assert.True(rig.Health.Current.IsOk);
        HostConfigTomlWriterTests.AssertConfigsEquivalent(ConfigParser.Parse(Clean), rig.Store.Current);
    }

    // -- every other unknown key is still reported -----------------------------------------------

    [Theory]
    [InlineData("start_with_windows = true", "", "", "start_with_windows")]
    [InlineData("", "start_with_window = true", "", "global.start_with_window")]
    [InlineData("", "Start_With_Windows = true", "", "global.Start_With_Windows")]
    [InlineData("", "", "start_with_windows = true", "hosts.nas.probe.start_with_windows")]
    [InlineData("", "", "[hosts.nas.session]\nstart_with_windows = true", "hosts.nas.session.start_with_windows")]
    [InlineData("", "", "[claude_sessions]\nstart_with_windows = true", "claude_sessions.start_with_windows")]
    [InlineData("", "", "[hosts.start_with_windows]\nstart_with_windows = true", "hosts.start_with_windows.start_with_windows")]
    [InlineData("deep_probe = true", "", "", "deep_probe")]
    [InlineData("", "deep_probe = true", "", "global.deep_probe")]
    [InlineData("", "", "deep_prob = true", "hosts.nas.probe.deep_prob")]
    [InlineData("", "", "Deep_Probe = true", "hosts.nas.probe.Deep_Probe")]
    [InlineData("", "", "[hosts.nas.session]\ndeep_probe = true", "hosts.nas.session.deep_probe")]
    [InlineData("", "", "[hosts.jump]\ndeep_probe = true", "hosts.jump.deep_probe")]
    [InlineData("", "", "[hosts.deep_probe.mount]\ndeep_probe = true", "hosts.deep_probe.mount.deep_probe")]
    public void ARetiredName_AnywhereButItsOwnTable_IsStillReported(
        string atRoot, string inGlobal, string inProbe, string expectedPath)
    {
        var toml = atRoot + "\n" + TomlFile(inGlobal, inProbe);

        Assert.Equal([expectedPath], UnknownConfigKeyFinder.Find(toml).Select(k => k.Path));
    }

    [Theory]
    [MemberData(nameof(RetiredKeyNames))]
    public async Task AnUnknownKeyBesideARetiredOne_IsReportedAlone_AndStillBlocksTheSave(string key)
    {
        using var rig = Rig.Load(_tempDirectory, FileWithRetired(key, "KEY = true\nmystery = 1"));
        var before = File.ReadAllBytes(rig.ConfigPath);

        var unknown = Assert.Single(rig.Store.UnknownKeys);
        Assert.EndsWith(".mystery", unknown.Path, StringComparison.Ordinal);
        Assert.Contains(rig.Health.Current.Issues, i => i.Code == HealthIssueCodes.ConfigUnknownKeys);

        var result = await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Add);

        Assert.False(result.Succeeded);
        Assert.Contains("mystery", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(key, result.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(rig.ConfigPath));
    }

    // -- saving ---------------------------------------------------------------------------------

    public static TheoryData<string> RetiredKeyNames => [.. RetiredKeys];

    [Theory]
    [MemberData(nameof(EverySpellingOfEveryRetiredKey))]
    public async Task SavingAHost_OverAFileWithARetiredKey_SucceedsAndDropsOnlyThatKey(string key, string spelling)
    {
        using var rig = Rig.Load(_tempDirectory, FileWithRetired(key, spelling));

        var result = await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Add);

        Assert.True(result.Succeeded, result.Error);
        var written = File.ReadAllText(rig.ConfigPath);
        Assert.DoesNotContain(WrittenLines(written), l => l.Contains(key, StringComparison.Ordinal));

        var expected = ConfigParser.Parse(Clean);
        var reparsed = ConfigParser.Parse(written);
        HostConfigTomlWriterTests.AssertConfigsEquivalent(
            expected with { Hosts = new Dictionary<string, HostConfig>(expected.Hosts) { ["jump"] = NewHost() } }, reparsed);
        Assert.Empty(UnknownConfigKeyFinder.Find(written));
    }

    [Theory]
    [MemberData(nameof(RetiredKeyNames))]
    public async Task DeletingAHost_OverAFileWithARetiredKey_SucceedsAndDropsTheKey(string key)
    {
        using var rig = Rig.Load(_tempDirectory, FileWithRetired(key, "KEY = \"not a bool\""));

        var result = await rig.Writer.DeleteHostAsync("nas");

        Assert.True(result.Succeeded, result.Error);
        var written = File.ReadAllText(rig.ConfigPath);
        Assert.DoesNotContain(WrittenLines(written), l => l.Contains(key, StringComparison.Ordinal));
        Assert.Empty(ConfigParser.Parse(written).Hosts);
    }

    [Fact]
    public void NeitherTheFirstRunFileNorTheExample_MentionsARetiredKey()
    {
        foreach (var text in new[] { FirstRunTemplate(), ReadExampleConfig() })
        {
            foreach (var key in RetiredKeys)
            {
                // Comments count here: the commented-out hosts are there to be uncommented.
                Assert.DoesNotContain(
                    text.Split('\n'),
                    l => l.TrimStart('#', ' ').StartsWith(key, StringComparison.Ordinal));
            }
        }
    }

    // -- helpers --------------------------------------------------------------------------------

    // By line, because mounted_deep_probe_interval_seconds is a live key that contains a retired one's name.
    private static IEnumerable<string> WrittenLines(string toml) =>
        toml.Split('\n').Where(l => !l.StartsWith("mounted_deep_probe_interval_seconds", StringComparison.Ordinal));

    private static string FirstRunTemplate() => Bosun.Hosting.FirstRunConfigTemplate.Content;

    private static HostConfig NewHost() => new()
    {
        Key = "jump",
        DisplayName = "Jump",
        Hostname = "jump.example.com",
        Port = 22,
        User = "someuser",
        IdentityFile = "~/.ssh/id_ed25519",
        Mount = new MountConfig { Mode = MountMode.None, VfsCacheMode = MountConfig.DefaultVfsCacheMode },
        Session = new SessionConfig(),
        Probe = NewHostDefaults.Create(ConfigParser.Parse(Clean), "jump").Probe,
    };

    private static string ReadExampleConfig()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Bosun.sln")))
        {
            dir = dir.Parent;
        }

        return File.ReadAllText(Path.Combine(
            dir?.FullName ?? throw new InvalidOperationException("Could not find Bosun.sln"), "config", "hosts.example.toml"));
    }

    /// <summary>The real store, writer and health reporter over one file in a temp directory, with a fake
    /// watcher and clock.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly FakeConfigFileWatcher _watcher = new();
        private readonly FakeTimeProvider _time = new();
        private readonly HostConfigStoreOptions _options = new();
        private readonly ConfigReloadHealthReporter _reporter;

        public string ConfigPath { get; }
        public HostConfigStore Store { get; }
        public HostConfigWriter Writer { get; }
        public AppHealthService Health { get; } = new(new FakeTimeProvider());

        private Rig(string directory, string toml)
        {
            Directory.CreateDirectory(directory);
            ConfigPath = Path.Combine(directory, "hosts.toml");
            File.WriteAllText(ConfigPath, toml);

            var reader = new FakeConfigFileReader { Content = toml, Source = () => File.ReadAllText(ConfigPath) };
            Store = HostConfigStore.Load("hosts.toml", reader, _watcher, _time, AlwaysExists, _options);
            Writer = new HostConfigWriter(ConfigPath, Store, AlwaysExists, new RecordingDelayTimeProvider());
            _reporter = new ConfigReloadHealthReporter(Store, Health, NullLogger.Instance);
        }

        public static Rig Load(string directory, string toml) => new(directory, toml);

        public void Edit(string toml)
        {
            File.WriteAllText(ConfigPath, toml);
            _watcher.RaiseChanged();
            _time.Advance(_options.DebounceDelay);
        }

        public void Dispose()
        {
            _reporter.Dispose();
            Store.Dispose();
            Health.Dispose();
        }
    }
}
