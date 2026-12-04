using Bosun.Configuration;
using Bosun.Health;
using Bosun.Repair;
using Bosun.Tests.Configuration.Fakes;
using Microsoft.Extensions.Logging;

namespace Bosun.Tests.Health;

/// <summary>
/// bs-kj5, part 1. A hand edit that fails to reload must be logged with every error and shown through
/// the health model until a later reload succeeds. Drives the REAL <see cref="HostConfigStore"/> (fake
/// reader, watcher and clock -- nothing on disk, no waiting) into the REAL <see cref="AppHealthService"/>,
/// so what is asserted is what the banner would read, not what a mock was told.
/// </summary>
public sealed class ConfigReloadHealthReporterTests : IDisposable
{
    private static readonly Func<string, bool> AlwaysExists = _ => true;

    private const string Valid = """
        [hosts.nas]
        display_name  = "NAS"
        hostname      = "nas.example.internal"
        port          = 22
        user          = "someuser"
        identity_file = "~/.ssh/id_ed25519"

          [hosts.nas.mount]
          mode           = "persistent"
          drive          = "N:"
          remote_path    = "/volume1/share"
          vfs_cache_mode = "writes"
          network_mode   = true

          [hosts.nas.session]
          tab_color    = "#2D5F3F"
          color_scheme = "Campbell"

          [hosts.nas.probe]
          interval_seconds = 60
          deep_probe       = true
        """;

    private static readonly string BadCacheMode = Valid.Replace("\"writes\"", "\"off\"", StringComparison.Ordinal);
    // Two rules broken at once (cache mode below the I6 minimum, and a system drive letter).
    private static readonly string TwoErrors = BadCacheMode.Replace("\"N:\"", "\"C:\"", StringComparison.Ordinal);
    private const string NotToml = "this is = [not toml";

    private readonly FakeConfigFileReader _reader = new() { Content = Valid };
    private readonly FakeConfigFileWatcher _watcher = new();
    private readonly FakeTimeProvider _storeTime = new();
    private readonly HostConfigStoreOptions _options = new();
    private readonly ListLogger _log = new();
    private readonly List<ConfigReloadFailedEventArgs> _failures = [];
    private readonly AppHealthService _health;
    private readonly HostConfigStore _store;
    private readonly ConfigReloadHealthReporter _reporter;

    public ConfigReloadHealthReporterTests()
    {
        _store = HostConfigStore.Load("hosts.toml", _reader, _watcher, _storeTime, AlwaysExists, _options);
        _health = new AppHealthService(new FakeTimeProvider());
        _store.ConfigReloadFailed += (_, e) => _failures.Add(e);
        _reporter = new ConfigReloadHealthReporter(_store, _health, _log);
    }

    public void Dispose()
    {
        _reporter.Dispose();
        _store.Dispose();
        _health.Dispose();
    }

    private void EditFile(string content)
    {
        _reader.Content = content;
        _watcher.RaiseChanged();
        _storeTime.Advance(_options.DebounceDelay);
    }

    private HealthIssue? ReloadIssue =>
        _health.Current.Issues.SingleOrDefault(i => i.Code == HealthIssueCodes.ConfigReloadFailed);

    [Fact]
    public void NothingIsReportedWhileTheFileLoads()
    {
        Assert.Null(ReloadIssue);

        EditFile(Valid.Replace("nas.example.internal", "other.example.internal", StringComparison.Ordinal));

        Assert.Null(ReloadIssue);
        Assert.True(_health.Current.IsOk);
    }

    [Fact]
    public void AValidationFailure_IsShownAsADegradedIssue_NamingEveryError()
    {
        EditFile(TwoErrors);

        var issue = Assert.IsType<HealthIssue>(ReloadIssue);
        Assert.Equal("config.reload-failed", issue.Code);
        Assert.Equal(HealthLevel.Degraded, issue.Severity);
        Assert.Equal("hosts.toml has errors and was not reloaded", issue.Title);

        var reported = Assert.Single(_failures);
        Assert.True(reported.Errors.Count >= 2, "the fixture is meant to break two rules");
        foreach (var error in reported.Errors)
        {
            Assert.Contains(error, issue.Detail, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AParseFailure_IsShownToo()
    {
        EditFile(NotToml);

        var issue = Assert.IsType<HealthIssue>(ReloadIssue);
        Assert.Equal(HealthLevel.Degraded, issue.Severity);
        Assert.False(string.IsNullOrWhiteSpace(issue.Detail));
        Assert.Equal(HealthLevel.Degraded, _health.Current.Level);
    }

    [Fact]
    public void TheFailureIsLogged_WithItsReasonAndEveryError()
    {
        EditFile(TwoErrors);

        var entry = Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("ValidationFailed", entry.Message, StringComparison.Ordinal);
        var reported = Assert.Single(_failures);
        foreach (var error in reported.Errors)
        {
            Assert.Contains(error, entry.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheIssueStaysUntilALaterReloadSucceeds_ThenClears()
    {
        EditFile(BadCacheMode);
        Assert.NotNull(ReloadIssue);

        // Nothing has changed on disk: still showing, no matter how long it has been.
        _storeTime.Advance(TimeSpan.FromHours(1));
        Assert.NotNull(ReloadIssue);

        EditFile(Valid);

        Assert.Null(ReloadIssue);
        Assert.True(_health.Current.IsOk);
    }

    [Fact]
    public void ASecondFailureReplacesTheDetail_AndKeepsFirstSeen()
    {
        EditFile(BadCacheMode);
        var first = Assert.IsType<HealthIssue>(ReloadIssue);

        EditFile(NotToml);

        var second = Assert.IsType<HealthIssue>(ReloadIssue);
        Assert.NotEqual(first.Detail, second.Detail);
        Assert.Equal(first.FirstSeenUtc, second.FirstSeenUtc);
        Assert.Single(_health.Current.Issues, i => i.Code == HealthIssueCodes.ConfigReloadFailed);
    }

    [Fact]
    public void ABosunOwnWrite_AlsoClearsIt()
    {
        // The store raises ConfigChanged for AdoptSelfWrite as well; nothing else is needed to know the
        // file loads again.
        EditFile(BadCacheMode);
        Assert.NotNull(ReloadIssue);

        _store.AdoptSelfWrite(_store.Current, Valid);

        Assert.Null(ReloadIssue);
    }

    [Fact]
    public void AfterDispose_NothingIsReportedOrCleared()
    {
        _reporter.Dispose();

        EditFile(BadCacheMode);

        Assert.Null(ReloadIssue);
        Assert.Empty(_log.Entries);
    }

    [Fact]
    public void TheBannerOffersNoRestartButtons_ForThisIssue()
    {
        // Restarting Bosun onto a hosts.toml that does not load makes things worse; the fix is editing the file.
        Assert.Empty(RepairActionPlan.ForIssue(HealthIssueCodes.ConfigReloadFailed));
        Assert.NotEmpty(RepairActionPlan.ForIssue(HealthIssueCodes.StartupConfigInvalid));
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
