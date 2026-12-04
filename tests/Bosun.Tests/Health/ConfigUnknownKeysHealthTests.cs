using Bosun.Configuration;
using Bosun.Health;
using Bosun.Repair;
using Bosun.Tests.Configuration.Fakes;
using Microsoft.Extensions.Logging;

namespace Bosun.Tests.Health;

/// <summary>
/// bs-0vp. A <c>hosts.toml</c> that loads but holds tables or keys Bosun does not recognise must be logged
/// once per load and shown as the Degraded <c>config.unknown-keys</c> health issue, until a load with none.
/// Drives the REAL <see cref="HostConfigStore"/> into the REAL <see cref="AppHealthService"/> with a fake
/// reader, watcher and clock.
/// </summary>
public sealed class ConfigUnknownKeysHealthTests : IDisposable
{
    private static readonly Func<string, bool> AlwaysExists = _ => true;

    private const string Clean = """
        [hosts.nas]
        display_name  = "NAS"
        hostname      = "nas.example.internal"
        port          = 22
        user          = "someuser"
        identity_file = "~/.ssh/id_ed25519"

          [hosts.nas.mount]
          mode = "none"

          [hosts.nas.probe]
          interval_seconds = 0
          deep_probe       = false
        """;

    private static readonly string OneUnknown = Clean.Replace("mode = \"none\"", "mode = \"none\"\n  drve = \"N:\"", StringComparison.Ordinal);
    private static readonly string TwoUnknown = OneUnknown + "\n\n[from_a_newer_bosun]\nx = 1\ny = 2\n";
    private const string NotToml = "this is = [not toml";

    private readonly FakeConfigFileReader _reader = new();
    private readonly FakeConfigFileWatcher _watcher = new();
    private readonly FakeTimeProvider _storeTime = new();
    private HostConfigStoreOptions _options = new();
    private readonly ListLogger _log = new();
    private readonly AppHealthService _health = new(new FakeTimeProvider());
    private HostConfigStore? _store;
    private ConfigReloadHealthReporter? _reporter;

    public void Dispose()
    {
        _reporter?.Dispose();
        _store?.Dispose();
        _health.Dispose();
    }

    /// <summary>Loads <paramref name="content"/> and starts the reporter, in the order StartupOrchestrator does.</summary>
    private void Start(string content)
    {
        _reader.Content = content;
        _store = HostConfigStore.Load("hosts.toml", _reader, _watcher, _storeTime, AlwaysExists, _options);
        _reporter = new ConfigReloadHealthReporter(_store, _health, _log);
    }

    private void EditFile(string content)
    {
        _reader.Content = content;
        _watcher.RaiseChanged();
        _storeTime.Advance(_options.DebounceDelay);
    }

    private HealthIssue? UnknownKeysIssue =>
        _health.Current.Issues.SingleOrDefault(i => i.Code == HealthIssueCodes.ConfigUnknownKeys);

    private IEnumerable<(LogLevel Level, string Message)> Warnings =>
        _log.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains("does not recognise", StringComparison.Ordinal));

    [Fact]
    public void ACleanFile_ReportsNothingAndLogsNothing()
    {
        Start(Clean);

        Assert.Null(UnknownKeysIssue);
        Assert.True(_health.Current.IsOk);
        Assert.Empty(_log.Entries);
    }

    [Fact]
    public void UnknownKeysFoundByTheInitialLoad_AreReportedWithoutAnyReload()
    {
        // The startup load raises no event, so the reporter has to ask the store when it starts.
        Start(OneUnknown);

        var issue = Assert.IsType<HealthIssue>(UnknownKeysIssue);
        Assert.Equal("config.unknown-keys", issue.Code);
        Assert.Equal(HealthLevel.Degraded, issue.Severity);
        Assert.Equal("hosts.nas.mount.drve (line 10)", UnknownConfigKey.Describe(_store!.UnknownKeys));
        Assert.Contains("hosts.nas.mount.drve (line 10)", issue.Detail, StringComparison.Ordinal);
        Assert.Contains("host editor will not save or delete until they are fixed or removed", issue.Detail, StringComparison.Ordinal);
        Assert.Equal(HealthLevel.Degraded, _health.Current.Level);
    }

    [Fact]
    public void TheInitialLoadLogsOneWarning_ListingEveryUnknownKey()
    {
        Start(TwoUnknown);

        var warning = Assert.Single(Warnings);
        Assert.Contains("2 setting(s)", warning.Message, StringComparison.Ordinal);
        Assert.Contains("hosts.nas.mount.drve (line 10)", warning.Message, StringComparison.Ordinal);
        Assert.Contains("from_a_newer_bosun (line 16)", warning.Message, StringComparison.Ordinal);
        // One issue, naming both.
        Assert.Contains("from_a_newer_bosun (line 16)", Assert.IsType<HealthIssue>(UnknownKeysIssue).Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void AReloadThatAddsAnUnknownKey_IsReportedAndLoggedOnce()
    {
        Start(Clean);

        EditFile(OneUnknown);

        Assert.NotNull(UnknownKeysIssue);
        Assert.Single(Warnings);
    }

    [Fact]
    public void EachLoadWithUnknownKeys_LogsItsOwnWarning_AndTheIssueIsReplacedNotDuplicated()
    {
        Start(OneUnknown);

        EditFile(TwoUnknown);

        Assert.Equal(2, Warnings.Count());
        var issue = Assert.IsType<HealthIssue>(UnknownKeysIssue);
        Assert.Contains("from_a_newer_bosun", issue.Detail, StringComparison.Ordinal);
        Assert.Single(_health.Current.Issues, i => i.Code == HealthIssueCodes.ConfigUnknownKeys);
    }

    [Fact]
    public void TheIssueClears_OnTheNextLoadWithNone()
    {
        Start(OneUnknown);
        Assert.NotNull(UnknownKeysIssue);

        EditFile(Clean);

        Assert.Null(UnknownKeysIssue);
        Assert.True(_health.Current.IsOk);
    }

    [Fact]
    public void TheIssueStays_WhileAnEditFailsToReload()
    {
        // The store keeps serving the earlier file; its unknown keys have not changed, so neither has the issue.
        Start(OneUnknown);

        EditFile(NotToml);

        Assert.NotNull(UnknownKeysIssue);
        Assert.NotNull(_health.Current.Issues.SingleOrDefault(i => i.Code == HealthIssueCodes.ConfigReloadFailed));
    }

    [Fact]
    public void ABosunOwnWrite_ClearsIt()
    {
        Start(OneUnknown);

        _store!.AdoptSelfWrite(ConfigParser.Parse(Clean), Clean);

        Assert.Null(UnknownKeysIssue);
    }

    [Fact]
    public void WhenTheCheckItselfThrows_TheIssueStillShows_SayingItCouldNotRun()
    {
        _options = new HostConfigStoreOptions { UnknownKeyFinder = (_, _) => throw new InvalidOperationException("boom") };

        Start(Clean);

        var issue = Assert.IsType<HealthIssue>(UnknownKeysIssue);
        Assert.Equal(HealthLevel.Degraded, issue.Severity);
        Assert.Contains("could not check hosts.toml for unknown keys: InvalidOperationException", issue.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void TheBannerOffersNoRepairButtons_ForThisIssue()
    {
        Assert.Empty(RepairActionPlan.ForIssue(HealthIssueCodes.ConfigUnknownKeys));
    }

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
