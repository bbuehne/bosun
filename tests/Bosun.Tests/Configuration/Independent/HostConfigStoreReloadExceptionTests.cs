using System.Security;
using Bosun.Configuration;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.Supervisor.Support;
using Microsoft.Extensions.Logging;

namespace Bosun.Tests.Configuration.Independent;

/// <summary>
/// bs-qgz4, written from the issue's decision and acceptance criteria and docs/ARCHITECTURE.md §6
/// ("Any read error ... is retried briefly and then reported the same way, and nothing in a reload
/// may escape its timer thread and end the process"), not from the fix's shape.
/// </summary>
/// <remarks>
/// <para>
/// <b>How "escaped the timer thread" is detected.</b> <see cref="FakeTimeProvider.Advance"/> fires
/// each due timer callback synchronously on the test thread, so an exception that escapes the
/// store's reload callback comes out of <c>Advance</c> itself. In production the same exception
/// would be unhandled on a thread-pool thread, which ends the process -- and with it the supervisor
/// that keeps I1 and I2 true for drives that are still mounted. Every advance in this file goes
/// through <see cref="Harness.AdvanceAndAssertNothingEscaped"/>.
/// </para>
/// <para>
/// <b>How "the in-flight flag settles" is detected.</b> <c>WaitForSettledStateAsync</c> (its <c>Failure</c>) is
/// what the host editor awaits before it writes. If the flag never settles it never returns, so
/// every await of it here is bounded (<see cref="SettleBound"/>): a regression fails with a
/// <see cref="TimeoutException"/> rather than hanging the suite. The bound is a hang guard only;
/// nothing in these tests depends on wall-clock timing.
/// </para>
/// <para>
/// Deterministic and disk-free: <see cref="FakeConfigFileReader"/>, <see cref="FakeConfigFileWatcher"/>,
/// <see cref="FakeTimeProvider"/>, an injected identity-file check. Never reads the real hosts.toml or
/// <c>~/.ssh</c>.
/// </para>
/// </remarks>
public sealed class HostConfigStoreReloadExceptionTests
{
    private static readonly TimeSpan SettleBound = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    // The settled answer's reload failure (bs-0vp renamed the wait and added unknown keys to it).
    private static async Task<ConfigReloadFailedEventArgs?> SettledFailureAsync(HostConfigStore store, CancellationToken cancellationToken) =>
        (await store.WaitForSettledStateAsync(cancellationToken).ConfigureAwait(false)).Failure;

    private const string DistinctMessage = "access to the config file was denied (bs-qgz4 test)";

    private const string ValidV1 = """
        [hosts.jump]
        display_name  = "Jump"
        hostname      = "jump-v1.example.com"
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

    private const string ValidV2 = """
        [hosts.jump]
        display_name  = "Jump"
        hostname      = "jump-v2.example.com"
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

    private const string MalformedToml = "[hosts.jump\nhostname = ";

    public static TheoryData<string> NonIoExceptionKinds =>
    [
        nameof(UnauthorizedAccessException),
        nameof(InvalidOperationException),
        nameof(NotSupportedException),
        nameof(SecurityException),
        nameof(ArgumentException),
    ];

    private static Exception MakeNonIo(string kind, string message) => kind switch
    {
        nameof(UnauthorizedAccessException) => new UnauthorizedAccessException(message),
        nameof(InvalidOperationException) => new InvalidOperationException(message),
        nameof(NotSupportedException) => new NotSupportedException(message),
        nameof(SecurityException) => new SecurityException(message),
        nameof(ArgumentException) => new ArgumentException(message),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    // ---------------------------------------------------------------- 1. non-IO read: retry, then ReadFailed

    /// <summary>
    /// <b>Catches:</b> the original bs-qgz4 bug -- a read catch that handles only
    /// <see cref="IOException"/>, so an ACL change (or any other non-IO read failure) escapes the timer
    /// callback and ends the process. Also catches a fix that swallows the exception without
    /// retrying (ReadCount below the budget), one that surfaces it under the wrong reason (it is a
    /// read problem, not a statement about the config's content), one that drops the real error
    /// text, and one that evicts the last valid config over it.
    /// </summary>
    [Theory]
    [MemberData(nameof(NonIoExceptionKinds))]
    public void A_non_IO_read_exception_is_retried_up_to_the_budget_then_surfaced_as_ReadFailed_with_its_message(string kind)
    {
        using var h = Harness.Create();
        var before = h.Store.Current;
        var readsAtLoad = h.Reader.ReadCount;

        for (var i = 0; i < h.Options.MaxReadAttempts; i++)
        {
            h.Reader.EnqueueThrow(MakeNonIo(kind, DistinctMessage));
        }

        h.Reader.Content = ValidV2;
        h.Watcher.RaiseChanged();
        h.AdvanceAndAssertNothingEscaped(h.WholeRetryWindow);

        Assert.Equal(h.Options.MaxReadAttempts, h.Reader.ReadCount - readsAtLoad);
        var failure = Assert.Single(h.Failures);
        Assert.Equal(ConfigReloadFailureReason.ReadFailed, failure.Reason);
        Assert.Contains(failure.Errors, e => e.Contains(DistinctMessage, StringComparison.Ordinal));
        Assert.Same(before, h.Store.Current);
        Assert.Empty(h.Changes);
    }

    /// <summary>
    /// <b>Catches:</b> a non-IO read failure that is retried on a different schedule from an
    /// <see cref="IOException"/> -- immediately (a tight loop against a file the user cannot read),
    /// without limit (never surfaced, and the host editor waits forever), or surfaced early before
    /// the budget is spent. Non-default options so the test cannot pass by coinciding with the
    /// defaults.
    /// </summary>
    [Fact]
    public void Non_IO_read_retries_are_ReadRetryDelay_apart_and_stop_at_MaxReadAttempts()
    {
        var options = new HostConfigStoreOptions
        {
            DebounceDelay = TimeSpan.FromSeconds(1),
            ReadRetryDelay = TimeSpan.FromMilliseconds(700),
            MaxReadAttempts = 4,
        };
        using var h = Harness.Create(options);
        var baseReads = h.Reader.ReadCount;
        int Reads() => h.Reader.ReadCount - baseReads;

        for (var i = 0; i < 10; i++)
        {
            h.Reader.EnqueueThrow(new UnauthorizedAccessException(DistinctMessage));
        }

        h.Watcher.RaiseChanged();

        h.AdvanceAndAssertNothingEscaped(options.DebounceDelay - Tick);
        Assert.Equal(0, Reads());
        h.AdvanceAndAssertNothingEscaped(Tick);
        Assert.Equal(1, Reads());

        for (var attempt = 2; attempt <= options.MaxReadAttempts; attempt++)
        {
            Assert.Empty(h.Failures);
            h.AdvanceAndAssertNothingEscaped(options.ReadRetryDelay - Tick);
            Assert.Equal(attempt - 1, Reads());
            h.AdvanceAndAssertNothingEscaped(Tick);
            Assert.Equal(attempt, Reads());
        }

        Assert.Equal(ConfigReloadFailureReason.ReadFailed, Assert.Single(h.Failures).Reason);

        h.AdvanceAndAssertNothingEscaped(TimeSpan.FromMinutes(10));
        Assert.Equal(options.MaxReadAttempts, Reads());
        Assert.Single(h.Failures);
    }

    // ---------------------------------------------------------------- 2. the in-flight flag settles

    /// <summary>
    /// <b>Catches:</b> the second half of bs-qgz4 -- an exhausted non-IO read that leaves the
    /// in-flight flag set, so a host-editor save waits until it is cancelled. Also catches a store
    /// that settles but answers "no failure" (the editor would then write over a file Bosun could
    /// not read), and one whose waiter returns a different failure object from the one it announced.
    /// The waiter is started mid-chain so it must genuinely be woken, not just find the flag clear.
    /// </summary>
    [Fact]
    public async Task After_an_exhausted_non_IO_read_the_settled_wait_completes_and_returns_that_failure()
    {
        using var h = Harness.Create();
        for (var i = 0; i < h.Options.MaxReadAttempts; i++)
        {
            h.Reader.EnqueueThrow(new UnauthorizedAccessException(DistinctMessage));
        }

        h.Watcher.RaiseChanged();
        h.AdvanceAndAssertNothingEscaped(h.Options.DebounceDelay);

        var wait = SettledFailureAsync(h.Store, CancellationToken.None);
        Assert.False(wait.IsCompleted, "the reload is mid-retry; the waiter must not answer from the pre-edit state");

        h.AdvanceAndAssertNothingEscaped(h.WholeRetryWindow);

        var settled = await wait.WaitAsync(SettleBound);
        var announced = Assert.Single(h.Failures);
        Assert.NotNull(settled);
        Assert.Same(announced, settled);
        Assert.Equal(ConfigReloadFailureReason.ReadFailed, settled!.Reason);
        Assert.Contains(settled.Errors, e => e.Contains(DistinctMessage, StringComparison.Ordinal));

        var askedAgain = await SettledFailureAsync(h.Store, CancellationToken.None).WaitAsync(SettleBound);
        Assert.Same(announced, askedAgain);
    }

    /// <summary>
    /// <b>Catches:</b> a non-IO read failure that latches -- the failure is never cleared, or the
    /// retry chain leaves the store unable to process the next save -- so the user fixes the file
    /// permissions, saves, and Bosun keeps refusing editor writes and showing the health issue.
    /// </summary>
    [Fact]
    public async Task A_later_successful_reload_clears_a_non_IO_read_failure()
    {
        using var h = Harness.Create();
        for (var i = 0; i < h.Options.MaxReadAttempts; i++)
        {
            h.Reader.EnqueueThrow(new UnauthorizedAccessException(DistinctMessage));
        }

        h.Watcher.RaiseChanged();
        h.AdvanceAndAssertNothingEscaped(h.WholeRetryWindow);
        Assert.NotNull(await SettledFailureAsync(h.Store, CancellationToken.None).WaitAsync(SettleBound));

        h.Reader.Content = ValidV2;
        h.Watcher.RaiseChanged();
        h.AdvanceAndAssertNothingEscaped(h.Options.DebounceDelay);

        Assert.Equal("jump-v2.example.com", h.Store.Current.Hosts["jump"].Hostname);
        Assert.Same(h.Store.Current, Assert.Single(h.Changes));
        Assert.Null(await SettledFailureAsync(h.Store, CancellationToken.None).WaitAsync(SettleBound));
    }

    // ---------------------------------------------------------------- 3. transient non-IO read, then success

    /// <summary>
    /// <b>Catches:</b> a non-IO read failure treated as terminal on first sight (surfaced without
    /// retrying, so a momentary access error reports a failure and blocks the editor), and an
    /// off-by-one in the budget for the non-IO path (succeeding on the last permitted attempt must
    /// still load). A failure surfaced and then overwritten by the success would show as a spurious
    /// <c>ConfigReloadFailed</c>; that is asserted absent.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)] // MaxReadAttempts - 1 with the default budget of 3
    public async Task A_non_IO_read_that_fails_then_succeeds_within_the_budget_loads_the_new_config_and_raises_no_failure(int failuresBeforeSuccess)
    {
        using var h = Harness.Create();
        Assert.True(failuresBeforeSuccess < h.Options.MaxReadAttempts, "test precondition: the success must fall within the budget");
        var baseReads = h.Reader.ReadCount;

        for (var i = 0; i < failuresBeforeSuccess; i++)
        {
            h.Reader.EnqueueThrow(new UnauthorizedAccessException(DistinctMessage));
        }

        h.Reader.Content = ValidV2;
        h.Watcher.RaiseChanged();
        h.AdvanceAndAssertNothingEscaped(h.WholeRetryWindow);

        Assert.Equal(failuresBeforeSuccess + 1, h.Reader.ReadCount - baseReads);
        Assert.Equal("jump-v2.example.com", h.Store.Current.Hosts["jump"].Hostname);
        Assert.Single(h.Changes);
        Assert.Empty(h.Failures);
        Assert.Null(await SettledFailureAsync(h.Store, CancellationToken.None).WaitAsync(SettleBound));
    }

    // ---------------------------------------------------------------- 4. nothing else escapes either

    /// <summary>
    /// <b>Catches:</b> a fix that guards only the FIRST read, so the reader throwing a different,
    /// non-IO exception on a retry escapes. Also pins which error text the user sees: the final
    /// attempt's, since that is the file's state now (see report: an interpretation).
    /// </summary>
    [Fact]
    public async Task The_reader_throwing_different_exceptions_on_retries_never_escapes_and_reports_the_last_error()
    {
        using var h = Harness.Create();
        const string lastMessage = "final attempt: operation not valid on this handle (bs-qgz4 test)";
        h.Reader.EnqueueThrow(new IOException("locked"));
        h.Reader.EnqueueThrow(new UnauthorizedAccessException(DistinctMessage));
        h.Reader.EnqueueThrow(new InvalidOperationException(lastMessage));
        var before = h.Store.Current;

        h.Watcher.RaiseChanged();
        h.AdvanceAndAssertNothingEscaped(h.WholeRetryWindow);

        var failure = Assert.Single(h.Failures);
        Assert.Equal(ConfigReloadFailureReason.ReadFailed, failure.Reason);
        Assert.Contains(failure.Errors, e => e.Contains(lastMessage, StringComparison.Ordinal));
        Assert.Same(before, h.Store.Current);
        Assert.Same(failure, await SettledFailureAsync(h.Store, CancellationToken.None).WaitAsync(SettleBound));
    }

    /// <summary>
    /// <b>Catches:</b> an unguarded <c>ConfigChanged</c> raise on the timer thread (a subscriber's bug
    /// ends the process), and a guard that misreads the handler's exception as a reload failure:
    /// recording one would put up the <c>config.reload-failed</c> health issue and make the host
    /// editor refuse every save, although <c>Current</c> is exactly what the file says. Also catches
    /// a guard that leaves the store unable to apply the next save.
    /// </summary>
    [Fact]
    public async Task A_throwing_ConfigChanged_handler_does_not_escape_and_the_successful_reload_stands()
    {
        using var h = Harness.Create();
        var thrown = new InvalidOperationException("subscriber bug (bs-qgz4 test)");
        var calls = 0;
        h.Store.ConfigChanged += (_, _) =>
        {
            calls++;
            throw thrown;
        };

        h.Reader.Content = ValidV2;
        h.Watcher.RaiseChanged();
        h.AdvanceAndAssertNothingEscaped(h.WholeRetryWindow);

        Assert.Equal(1, calls);
        Assert.Equal("jump-v2.example.com", h.Store.Current.Hosts["jump"].Hostname);
        Assert.Empty(h.Failures);
        Assert.Null(await SettledFailureAsync(h.Store, CancellationToken.None).WaitAsync(SettleBound));

        h.Reader.Content = ValidV1;
        h.Watcher.RaiseChanged();
        h.AdvanceAndAssertNothingEscaped(h.WholeRetryWindow);

        Assert.Equal(2, calls);
        Assert.Equal("jump-v1.example.com", h.Store.Current.Hosts["jump"].Hostname);
        Assert.Empty(h.Failures);
    }

    /// <summary>
    /// <b>Catches:</b> an unguarded <c>ConfigReloadFailed</c> raise on the timer thread, and a guard
    /// that, on catching the handler's exception, surfaces a second "unexpected" failure -- which
    /// both replaces the real ParseFailed (the user is told the file could not be read when it is
    /// malformed) and calls the throwing handler again.
    /// </summary>
    [Fact]
    public async Task A_throwing_ConfigReloadFailed_handler_on_a_parse_failure_does_not_escape_and_the_parse_failure_stands()
    {
        using var h = Harness.Create(subscribeRecorders: false);
        var calls = 0;
        var seen = new List<ConfigReloadFailedEventArgs>();
        h.Store.ConfigReloadFailed += (_, e) =>
        {
            calls++;
            seen.Add(e);
            throw new InvalidOperationException("failure-subscriber bug (bs-qgz4 test)");
        };
        var before = h.Store.Current;

        h.Reader.Content = MalformedToml;
        h.Watcher.RaiseChanged();
        h.AdvanceAndAssertNothingEscaped(h.WholeRetryWindow);

        Assert.Equal(1, calls);
        Assert.Equal(ConfigReloadFailureReason.ParseFailed, seen[0].Reason);
        Assert.Same(before, h.Store.Current);
        var settled = await SettledFailureAsync(h.Store, CancellationToken.None).WaitAsync(SettleBound);
        Assert.Same(seen[0], settled);
    }

    /// <summary>
    /// <b>Catches:</b> the same unguarded failure raise, on the bs-qgz4 path itself (an exhausted
    /// non-IO read), and a guard that leaves the in-flight flag set or the timer slot broken after
    /// the handler throws, so the next save is never applied.
    /// </summary>
    [Fact]
    public async Task A_throwing_ConfigReloadFailed_handler_on_an_exhausted_non_IO_read_does_not_escape_and_the_store_recovers()
    {
        using var h = Harness.Create(subscribeRecorders: false);
        var calls = 0;
        h.Store.ConfigReloadFailed += (_, _) =>
        {
            calls++;
            throw new InvalidOperationException("failure-subscriber bug (bs-qgz4 test)");
        };

        for (var i = 0; i < h.Options.MaxReadAttempts; i++)
        {
            h.Reader.EnqueueThrow(new UnauthorizedAccessException(DistinctMessage));
        }

        h.Watcher.RaiseChanged();
        h.AdvanceAndAssertNothingEscaped(h.WholeRetryWindow);

        Assert.Equal(1, calls);
        var settled = await SettledFailureAsync(h.Store, CancellationToken.None).WaitAsync(SettleBound);
        Assert.NotNull(settled);
        Assert.Equal(ConfigReloadFailureReason.ReadFailed, settled!.Reason);
        Assert.Contains(settled.Errors, e => e.Contains(DistinctMessage, StringComparison.Ordinal));

        h.Reader.Content = ValidV2;
        h.Watcher.RaiseChanged();
        h.AdvanceAndAssertNothingEscaped(h.Options.DebounceDelay);

        Assert.Equal("jump-v2.example.com", h.Store.Current.Hosts["jump"].Hostname);
        Assert.Null(await SettledFailureAsync(h.Store, CancellationToken.None).WaitAsync(SettleBound));
    }

    /// <summary>
    /// <b>Catches:</b> a fix that guards only the read, while an exception from later in the attempt
    /// -- here the injected identity-file check throwing during validation -- still escapes. Also
    /// catches a guard that swallows it but leaves the in-flight flag set, and one that settles with
    /// NO failure: the bs-kj5 contract is that <c>null</c> means "Current is what the file says",
    /// and here it is not, so a null answer would let the host editor write over an edit Bosun never
    /// loaded. And catches a store that latches after it.
    /// </summary>
    [Fact]
    public async Task An_exception_later_in_the_attempt_does_not_escape_leaves_Current_and_is_reported_as_a_failure()
    {
        var checkThrows = false;
        var thrown = new InvalidOperationException("identity check blew up (bs-qgz4 test)");
        using var h = Harness.Create(identityFileExists: _ => checkThrows ? throw thrown : true);
        var before = h.Store.Current;

        checkThrows = true;
        h.Reader.Content = ValidV2;
        h.Watcher.RaiseChanged();
        h.AdvanceAndAssertNothingEscaped(h.WholeRetryWindow);

        Assert.Same(before, h.Store.Current);
        Assert.Empty(h.Changes);
        var failure = Assert.Single(h.Failures);
        Assert.Equal(ConfigReloadFailureReason.Unexpected, failure.Reason); // the file was read; not ReadFailed
        Assert.Contains(failure.Errors, e => e.Contains(thrown.Message, StringComparison.Ordinal));
        var settled = await SettledFailureAsync(h.Store, CancellationToken.None).WaitAsync(SettleBound);
        Assert.Same(failure, settled);

        checkThrows = false;
        h.Watcher.RaiseChanged();
        h.AdvanceAndAssertNothingEscaped(h.Options.DebounceDelay);

        Assert.Equal("jump-v2.example.com", h.Store.Current.Hosts["jump"].Hostname);
        Assert.Null(await SettledFailureAsync(h.Store, CancellationToken.None).WaitAsync(SettleBound));
    }

    // ---------------------------------------------------------------- 5. the optional logger

    public static TheoryData<string> UnexpectedExceptionSources =>
    [
        "ConfigChanged handler",
        "ConfigReloadFailed handler",
        "identity-file check",
    ];

    /// <summary>
    /// <b>Catches:</b> an unexpected exception that the guard swallows silently. Swallowing is what
    /// keeps the process alive, but a subscriber bug that is neither surfaced as a failure (the
    /// handler cases) nor logged leaves no trace anywhere. Asserts the logged exception is the
    /// thrown instance, so a generic "something failed" line without it does not pass.
    /// </summary>
    [Theory]
    [MemberData(nameof(UnexpectedExceptionSources))]
    public void An_unexpected_exception_in_a_reload_is_logged_at_Error_with_the_exception(string source)
    {
        var logger = new CapturingLogger<HostConfigStore>();
        var thrown = new InvalidOperationException($"{source} threw (bs-qgz4 test)");
        var checkThrows = false;
        using var h = Harness.Create(
            identityFileExists: _ => checkThrows ? throw thrown : true,
            logger: logger,
            subscribeRecorders: false);

        switch (source)
        {
            case "ConfigChanged handler":
                h.Store.ConfigChanged += (_, _) => throw thrown;
                h.Reader.Content = ValidV2;
                break;
            case "ConfigReloadFailed handler":
                h.Store.ConfigReloadFailed += (_, _) => throw thrown;
                h.Reader.Content = MalformedToml;
                break;
            case "identity-file check":
                checkThrows = true;
                h.Reader.Content = ValidV2;
                break;
        }

        h.Watcher.RaiseChanged();
        h.AdvanceAndAssertNothingEscaped(h.WholeRetryWindow);

        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && ReferenceEquals(e.Exception, thrown));
    }

    private sealed class Harness : IDisposable
    {
        public required HostConfigStore Store { get; init; }
        public required FakeConfigFileReader Reader { get; init; }
        public required FakeConfigFileWatcher Watcher { get; init; }
        public required FakeTimeProvider Time { get; init; }
        public required HostConfigStoreOptions Options { get; init; }
        public List<BosunConfig> Changes { get; } = [];
        public List<ConfigReloadFailedEventArgs> Failures { get; } = [];

        /// <summary>Long enough for the debounce and every read attempt to have run.</summary>
        public TimeSpan WholeRetryWindow => Options.DebounceDelay + (Options.ReadRetryDelay * Options.MaxReadAttempts);

        public static Harness Create(
            HostConfigStoreOptions? options = null,
            Func<string, bool>? identityFileExists = null,
            ILogger? logger = null,
            bool subscribeRecorders = true)
        {
            options ??= new HostConfigStoreOptions();
            var reader = new FakeConfigFileReader { Content = ValidV1 };
            var watcher = new FakeConfigFileWatcher();
            var time = new FakeTimeProvider();

            var store = HostConfigStore.Load(
                "hosts.toml",
                reader,
                watcher,
                time,
                identityFileExists ?? (_ => true),
                options,
                logger: logger);

            var harness = new Harness
            {
                Store = store,
                Reader = reader,
                Watcher = watcher,
                Time = time,
                Options = options,
            };

            if (subscribeRecorders)
            {
                store.ConfigChanged += (_, e) => harness.Changes.Add(e.Config);
                store.ConfigReloadFailed += (_, e) => harness.Failures.Add(e);
            }

            return harness;
        }

        public void AdvanceAndAssertNothingEscaped(TimeSpan delta)
        {
            var escaped = Record.Exception(() => Time.Advance(delta));
            Assert.True(
                escaped is null,
                $"an exception escaped the reload timer callback (in production: unhandled on a thread-pool thread, ending the process): {escaped}");
        }

        public void Dispose() => Store.Dispose();
    }
}
