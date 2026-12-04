using Bosun.Configuration;
using Bosun.Tests.Configuration.Fakes;

namespace Bosun.Tests.Configuration;

/// <summary>
/// bs-0vp. <see cref="HostConfigStore.UnknownKeys"/> describes the file <see cref="HostConfigStore.Current"/>
/// was built from: set by the initial load and every successful reload, kept through a failed one, emptied by
/// Bosun's own write. Fake reader, watcher and clock; nothing on disk.
/// </summary>
public sealed class HostConfigStoreUnknownKeysTests : IDisposable
{
    private static readonly Func<string, bool> AlwaysExists = _ => true;

    private const string Clean = """
        [hosts.jump]
        display_name  = "Jump"
        hostname      = "jump.example.com"
        port          = 22
        user          = "someuser"
        identity_file = "~/.ssh/id_ed25519"

          [hosts.jump.mount]
          mode = "none"

          [hosts.jump.probe]
          interval_seconds = 0
          deep_probe       = false
        """;

    private static readonly string Misspelt = Clean.Replace("mode = \"none\"", "mode = \"none\"\n  moode = \"none\"", StringComparison.Ordinal);

    private readonly FakeConfigFileReader _reader = new();
    private readonly FakeConfigFileWatcher _watcher = new();
    private readonly FakeTimeProvider _time = new();
    private readonly HostConfigStoreOptions _options = new();
    private HostConfigStore? _store;

    public void Dispose() => _store?.Dispose();

    private HostConfigStore Load(string content)
    {
        _reader.Content = content;
        return _store = HostConfigStore.Load("hosts.toml", _reader, _watcher, _time, AlwaysExists, _options);
    }

    private void EditFile(string content)
    {
        _reader.Content = content;
        _watcher.RaiseChanged();
        _time.Advance(_options.DebounceDelay);
    }

    [Fact]
    public void ACleanFile_HasNoUnknownKeys()
    {
        Assert.Empty(Load(Clean).UnknownKeys);
    }

    [Fact]
    public void TheInitialLoad_AdoptsAFileWithUnknownKeys_AndReportsThem()
    {
        var store = Load(Misspelt);

        // Not a config error: the file loaded and is Current.
        Assert.Contains("jump", store.Current.Hosts.Keys);
        Assert.Equal(["hosts.jump.mount.moode (line 10)"], store.UnknownKeys.Select(k => k.ToString()));
    }

    [Fact]
    public void AReloadThatAddsAnUnknownKey_AdoptsTheFile_RaisesConfigChanged_AndReportsIt()
    {
        var store = Load(Clean);
        var changed = 0;
        var failed = 0;
        store.ConfigChanged += (_, _) => changed++;
        store.ConfigReloadFailed += (_, _) => failed++;

        EditFile(Misspelt);

        Assert.Equal(1, changed);
        Assert.Equal(0, failed);
        Assert.Equal(["hosts.jump.mount.moode (line 10)"], store.UnknownKeys.Select(k => k.ToString()));
    }

    [Fact]
    public void TheListIsAlreadyUpToDate_WhenConfigChangedIsRaised()
    {
        // A handler reading UnknownKeys from ConfigChanged must see the load it was told about.
        var store = Load(Clean);
        IReadOnlyList<UnknownConfigKey>? seen = null;
        store.ConfigChanged += (_, _) => seen = store.UnknownKeys;

        EditFile(Misspelt);

        Assert.Equal(["hosts.jump.mount.moode (line 10)"], seen!.Select(k => k.ToString()));
    }

    [Fact]
    public void AReloadThatFixesTheKey_EmptiesTheList()
    {
        var store = Load(Misspelt);

        EditFile(Clean);

        Assert.Empty(store.UnknownKeys);
    }

    [Fact]
    public void AFailedReload_LeavesTheListOfTheFileCurrentWasBuiltFrom()
    {
        var store = Load(Misspelt);

        EditFile("this is = [not toml");

        Assert.Equal(["hosts.jump.mount.moode (line 10)"], store.UnknownKeys.Select(k => k.ToString()));
    }

    [Fact]
    public void ABosunWrite_EmptiesTheList()
    {
        var store = Load(Misspelt);

        store.AdoptSelfWrite(ConfigParser.Parse(Clean), Clean);

        Assert.Empty(store.UnknownKeys);
    }
}
