using Bosun.Configuration;
using Bosun.Tests.Configuration.Fakes;
using Microsoft.Extensions.Logging;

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
    private HostConfigStoreOptions _options = new();
    private HostConfigStore? _store;

    public void Dispose() => _store?.Dispose();

    private HostConfigStore Load(string content, ILogger? logger = null)
    {
        _reader.Content = content;
        return _store = HostConfigStore.Load("hosts.toml", _reader, _watcher, _time, AlwaysExists, _options, logger: logger);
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

    // -- the check itself throws: fail closed, never out of a load ------------------------------------

    private const string CheckFailedText = "(could not check hosts.toml for unknown keys: InvalidOperationException)";

    private static IReadOnlyList<UnknownConfigKey> Throwing(string text, string sourceName) =>
        throw new InvalidOperationException("simulated Tomlyn surprise");

    [Fact]
    public void AnInitialLoad_WhoseCheckThrows_StillLoads_LogsAnError_AndFailsClosed()
    {
        _options = new HostConfigStoreOptions { UnknownKeyFinder = Throwing };
        var log = new ErrorLog();

        var store = Load(Clean, log);

        Assert.Contains("jump", store.Current.Hosts.Keys);
        var entry = Assert.Single(store.UnknownKeys);
        Assert.Equal(CheckFailedText, entry.ToString());
        Assert.IsType<InvalidOperationException>(Assert.Single(log.Errors));
    }

    [Fact]
    public void AReload_WhoseCheckThrows_DoesNotThrowOnTheTimerThread_AndFailsClosed()
    {
        _options = new HostConfigStoreOptions { UnknownKeyFinder = Throwing };
        var log = new ErrorLog();
        var store = Load(Clean, log);
        var changed = 0;
        store.ConfigChanged += (_, _) => changed++;

        // The timer callback runs inside Advance; an exception escaping the store would surface here.
        EditFile(Clean.Replace("jump.example.com", "other.example.com", StringComparison.Ordinal));

        Assert.Equal(1, changed);
        Assert.Equal("other.example.com", store.Current.Hosts["jump"].Hostname);
        Assert.Equal(CheckFailedText, Assert.Single(store.UnknownKeys).ToString());
        Assert.Equal(2, log.Errors.Count);
    }

    [Fact]
    public async Task WhenTheCheckCouldNotRun_TheWriterRefuses_AndWritesNothing()
    {
        _options = new HostConfigStoreOptions { UnknownKeyFinder = Throwing };
        var store = Load(Clean);
        var path = Path.Combine(Path.GetTempPath(), "bosun-tests", "unknown-keys-check", Guid.NewGuid().ToString("N"), "hosts.toml");
        var writer = new HostConfigWriter(path, store, AlwaysExists);

        var result = await writer.DeleteHostAsync("jump");

        Assert.False(result.Succeeded);
        Assert.Contains(CheckFailedText, result.Error, StringComparison.Ordinal);
        Assert.Contains("Nothing was saved.", result.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(path));
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
    }

    private sealed class ErrorLog : ILogger
    {
        public List<Exception?> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
            {
                Errors.Add(exception);
            }
        }
    }
}
