using Bosun.Configuration;
using Bosun.Health;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.Supervisor.Support;
using Microsoft.Extensions.Logging;

namespace Bosun.Tests.Configuration.Independent;

/// <summary>
/// bs-n80q and bs-yyjw, written from the issues and the orchestrator's spec, not from the fix's shape.
/// <see cref="HostConfigStore.ConfigChanged"/> and <see cref="HostConfigStore.ConfigReloadFailed"/> must
/// reach every subscriber even when an earlier one throws; each handler exception is logged at Error;
/// nothing propagates to whoever raised the event. The raisers are: a successful reload and a failed
/// reload of every reason (both on the store's timer thread), and <c>AdoptSelfWrite</c>, which
/// <see cref="HostConfigWriter"/> calls on the host editor's save after the file is written.
/// </summary>
/// <remarks>
/// <para>
/// <b>How "propagated to the raiser" is detected.</b> <see cref="FakeTimeProvider.Advance"/> fires due
/// timer callbacks synchronously on the test thread, so an exception escaping a reload comes out of
/// <c>Advance</c>; <c>AdoptSelfWrite</c> is called directly and any exception comes out of the call.
/// Both go through <see cref="Harness.Raise"/>, which asserts nothing escaped.
/// </para>
/// <para>
/// <b>Waits are bounded.</b> Every await of the settled-state API, and every cross-thread read made
/// from inside a handler, has a bound (<see cref="Bound"/>), so a regression that deadlocks or never
/// settles fails with a timeout instead of hanging the suite. Nothing depends on wall-clock timing.
/// </para>
/// <para>
/// Disk-free except for the <see cref="HostConfigWriter"/> tests, which write a real file under a
/// GUID folder in <c>%TEMP%</c> (deleted in <see cref="Dispose"/>). The store's own reads always come
/// from <see cref="FakeConfigFileReader"/>; nothing reads the real <c>hosts.toml</c>, <c>~/.ssh</c>, or
/// anything under <c>%LOCALAPPDATA%\Bosun\</c>.
/// </para>
/// </remarks>
public sealed class HostConfigStoreEventDeliveryTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private const string HostTemplate = """
        [hosts.KEY]
        display_name  = "DISPLAY"
        hostname      = "HOSTNAME"
        port          = 22
        user          = "someuser"
        identity_file = "~/.ssh/id_ed25519"

          [hosts.KEY.mount]
          mode = "none"

          [hosts.KEY.session]
          autostart    = true
          reconnect    = true
          tmux         = false
          tab_color    = "#3A4A6B"
          color_scheme = "Campbell"

          [hosts.KEY.probe]
          interval_seconds = 0
          deep_probe       = false

        """;

    private static readonly string ValidV1 = Host("jump", "Jump", "jump-v1.example.com");
    private static readonly string ValidV2 = Host("jump", "Jump", "jump-v2.example.com");
    private static readonly string TwoHosts = ValidV1 + Host("spare", "Spare", "spare.example.com");

    private const string MalformedToml = "[hosts.jump\nhostname = ";

    private readonly string _tempDirectory =
        Path.Combine(Path.GetTempPath(), "bosun-tests", "config-event-delivery", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    private static string Host(string key, string display, string hostname) =>
        HostTemplate
            .Replace("KEY", key, StringComparison.Ordinal)
            .Replace("DISPLAY", display, StringComparison.Ordinal)
            .Replace("HOSTNAME", hostname, StringComparison.Ordinal);

    /// <summary>Every path that raises one of the two events.</summary>
    public enum Raiser
    {
        ReloadSucceeded,
        SelfWriteAdopted,
        ParseFailed,
        ValidationFailed,
        ReadFailed,
        Unexpected,
    }

    private static bool RaisesConfigChanged(Raiser r) => r is Raiser.ReloadSucceeded or Raiser.SelfWriteAdopted;

    private static ConfigReloadFailureReason ExpectedReason(Raiser r) => r switch
    {
        Raiser.ParseFailed => ConfigReloadFailureReason.ParseFailed,
        Raiser.ValidationFailed => ConfigReloadFailureReason.ValidationFailed,
        Raiser.ReadFailed => ConfigReloadFailureReason.ReadFailed,
        Raiser.Unexpected => ConfigReloadFailureReason.Unexpected,
        _ => throw new ArgumentOutOfRangeException(nameof(r), r, "raises ConfigChanged, not ConfigReloadFailed"),
    };

    public static TheoryData<Raiser> AllRaisers => [.. Enum.GetValues<Raiser>()];

    public static TheoryData<Raiser> FailureRaisers =>
        [Raiser.ParseFailed, Raiser.ValidationFailed, Raiser.ReadFailed, Raiser.Unexpected];

    public static TheoryData<Raiser> TimerRaisers =>
        [Raiser.ReloadSucceeded, Raiser.ParseFailed, Raiser.ValidationFailed, Raiser.ReadFailed, Raiser.Unexpected];

    /// <summary>Which of three handlers throw: first, middle, last, all, and both ends.</summary>
    public static TheoryData<Raiser, string> RaisersByThrowerPositions
    {
        get
        {
            var data = new TheoryData<Raiser, string>();
            foreach (var raiser in Enum.GetValues<Raiser>())
            {
                foreach (var positions in new[] { "0", "1", "2", "0,1,2", "0,2" })
                {
                    data.Add(raiser, positions);
                }
            }

            return data;
        }
    }

    public static TheoryData<Raiser, string> RaisersByExceptionKind
    {
        get
        {
            var data = new TheoryData<Raiser, string>();
            foreach (var raiser in Enum.GetValues<Raiser>())
            {
                foreach (var kind in ExceptionKinds)
                {
                    data.Add(raiser, kind);
                }
            }

            return data;
        }
    }

    private static readonly string[] ExceptionKinds =
    [
        nameof(OperationCanceledException),
        nameof(TaskCanceledException),
        nameof(AggregateException),
        nameof(IOException),
        nameof(UnauthorizedAccessException),
    ];

    private static Exception MakeException(string kind, string message) => kind switch
    {
        nameof(OperationCanceledException) => new OperationCanceledException(message),
        nameof(TaskCanceledException) => new TaskCanceledException(message),
        nameof(AggregateException) => new AggregateException(message, new InvalidOperationException("inner")),
        nameof(IOException) => new IOException(message),
        nameof(UnauthorizedAccessException) => new UnauthorizedAccessException(message),
        nameof(InvalidOperationException) => new InvalidOperationException(message),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private static int ErrorLogsOf(CapturingLogger<HostConfigStore> logger, Exception thrown) =>
        logger.Entries.Count(e => e.Level == LogLevel.Error && ReferenceEquals(e.Exception, thrown));

    /// <summary>Reports the writer's own diagnosis (I/O message or validation errors) when a save did
    /// not succeed, rather than a bare "Expected: True".</summary>
    private static void AssertSucceeded(HostConfigWriteResult result) =>
        Assert.True(
            result.Succeeded,
            $"the save did not succeed. Error='{result.Error}'; ValidationErrors=[{string.Join("; ", result.ValidationErrors)}]");

    // ================================================================ 1. delivery to every subscriber

    /// <summary>
    /// <b>Catches:</b> the bs-n80q bug -- a plain multicast invoke, where the first throwing handler
    /// skips every handler after it (the health reporter among them) -- on every raiser, including
    /// <c>AdoptSelfWrite</c> (bs-yyjw: before the fix its exception reached the caller). Also catches
    /// a fix that delivers to the rest but calls a handler twice (a retry of the thrower, or a second
    /// pass), one that stops after the second thrower, and one that hands later handlers the wrong
    /// payload.
    /// </summary>
    [Theory]
    [MemberData(nameof(RaisersByThrowerPositions))]
    public void Every_subscriber_gets_the_event_exactly_once_whichever_handlers_throw(Raiser raiser, string throwerPositions)
    {
        using var h = Harness.Create();
        var throwers = throwerPositions.Split(',').Select(int.Parse).ToHashSet();
        var calls = new int[3];
        var payloads = new object?[3];

        for (var i = 0; i < 3; i++)
        {
            var index = i;
            h.Subscribe(raiser, args =>
            {
                calls[index]++;
                payloads[index] = args;
                if (throwers.Contains(index))
                {
                    throw new InvalidOperationException($"handler {index} bug (bs-n80q test)");
                }
            });
        }

        h.Raise(raiser);

        Assert.Equal([1, 1, 1], calls);
        foreach (var payload in payloads)
        {
            if (RaisesConfigChanged(raiser))
            {
                var changed = Assert.IsType<ConfigChangedEventArgs>(payload);
                Assert.Equal("jump-v2.example.com", changed.Config.Hosts["jump"].Hostname);
            }
            else
            {
                Assert.Equal(ExpectedReason(raiser), Assert.IsType<ConfigReloadFailedEventArgs>(payload).Reason);
            }
        }
    }

    /// <summary>
    /// <b>Catches:</b> a guard that filters what it catches -- for example
    /// <c>catch (Exception ex) when (ex is not OperationCanceledException)</c>, a reflex in async code,
    /// or one that catches only the exception types a config reload is expected to produce -- so a
    /// handler throwing a cancellation, an aggregate, or an I/O exception still skips the subscribers
    /// after it or still reaches the raiser.
    /// </summary>
    [Theory]
    [MemberData(nameof(RaisersByExceptionKind))]
    public void Any_exception_kind_from_a_handler_is_contained_and_the_next_subscriber_still_runs(Raiser raiser, string kind)
    {
        var logger = new CapturingLogger<HostConfigStore>();
        using var h = Harness.Create(logger);
        var thrown = MakeException(kind, $"{kind} from a handler (bs-n80q test)");
        var nextCalls = 0;
        h.Subscribe(raiser, _ => throw thrown);
        h.Subscribe(raiser, _ => nextCalls++);

        h.Raise(raiser);

        Assert.Equal(1, nextCalls);
        Assert.Equal(1, ErrorLogsOf(logger, thrown));
    }

    // ================================================================ 2. logging

    /// <summary>
    /// <b>Catches:</b> a guard that swallows a handler's exception silently (the subscriber's bug leaves
    /// no trace), one that logs only the first failure of a raise, one that logs below Error, one that
    /// logs a generic line without the exception, and one that logs the same failure twice (for
    /// example the per-handler guard and the timer-thread backstop from bs-qgz4 both logging it).
    /// </summary>
    [Theory]
    [MemberData(nameof(AllRaisers))]
    public void Each_handler_exception_is_logged_at_Error_exactly_once_with_the_thrown_instance(Raiser raiser)
    {
        var logger = new CapturingLogger<HostConfigStore>();
        using var h = Harness.Create(logger);
        var first = new InvalidOperationException("first handler bug (bs-n80q test)");
        var last = new InvalidOperationException("last handler bug (bs-n80q test)");
        h.Subscribe(raiser, _ => throw first);
        h.Subscribe(raiser, _ => { });
        h.Subscribe(raiser, _ => throw last);

        h.Raise(raiser);

        Assert.Equal(1, ErrorLogsOf(logger, first));
        Assert.Equal(1, ErrorLogsOf(logger, last));
    }

    // ================================================================ 3. outcome first, lock free

    /// <summary>
    /// <b>Catches:</b> a fix that raises the event while still holding the store's lock (tempting, to
    /// make "record the outcome and tell subscribers" look atomic), or that records the outcome only
    /// after the handlers ran. A handler that hands work to another thread and waits on it -- here: read
    /// <c>Current</c> and the settled state from a pool thread -- would then deadlock or see the old
    /// state. The first handler throws, so the check also covers the state after a throwing handler:
    /// a successful change must read as no failure, and a failure must read as that same failure.
    /// </summary>
    [Theory]
    [MemberData(nameof(AllRaisers))]
    public void A_later_handler_sees_the_recorded_outcome_from_another_thread_without_blocking(Raiser raiser)
    {
        using var h = Harness.Create();
        var before = h.Store.Current;
        BosunConfig? currentSeen = null;
        HostConfigStore.SettledConfigFile? settledSeen = null;
        object? args = null;
        var completed = false;

        h.Subscribe(raiser, _ => throw new InvalidOperationException("earlier handler bug (bs-n80q test)"));
        h.Subscribe(raiser, e =>
        {
            args = e;
            using var cts = new CancellationTokenSource(Bound);
            var work = Task.Run(async () =>
            {
                currentSeen = h.Store.Current;
                settledSeen = await h.Store.WaitForSettledStateAsync(cts.Token).ConfigureAwait(false);
            });
            completed = work.Wait(Bound) && work.IsCompletedSuccessfully;
        });

        h.Raise(raiser);

        Assert.True(completed, "a handler could not read the store from another thread while the event was being raised");
        Assert.NotNull(settledSeen);
        if (RaisesConfigChanged(raiser))
        {
            Assert.Same(((ConfigChangedEventArgs)args!).Config, currentSeen);
            Assert.Null(settledSeen!.Failure);
        }
        else
        {
            Assert.Same(before, currentSeen);
            Assert.Same(args, settledSeen!.Failure);
        }
    }

    /// <summary>
    /// <b>Catches:</b> a fix that, when a handler throws, never completes the settle the host editor
    /// awaits before writing (so a save waits until it is cancelled), or completes it with the wrong
    /// answer -- a recorded failure after a successful reload (the editor then refuses every save) or no
    /// failure after a failed one (the editor writes over an edit Bosun could not load). The waiter is
    /// started while the reload is still pending so it must be woken, and every handler throws.
    /// </summary>
    [Theory]
    [MemberData(nameof(TimerRaisers))]
    public async Task A_settled_wait_started_before_the_reload_completes_when_every_handler_throws(Raiser raiser)
    {
        using var h = Harness.Create();
        object? announced = null;
        h.Subscribe(raiser, e =>
        {
            announced = e;
            throw new InvalidOperationException("handler one bug (bs-n80q test)");
        });
        h.Subscribe(raiser, _ => throw new InvalidOperationException("handler two bug (bs-n80q test)"));

        h.Arm(raiser);
        h.Watcher.RaiseChanged();
        var wait = h.Store.WaitForSettledStateAsync(CancellationToken.None);
        Assert.False(wait.IsCompleted, "test precondition: a reload is pending, so the wait must not answer yet");

        h.AdvanceAndAssertNothingEscaped(h.WholeRetryWindow);

        var settled = await wait.WaitAsync(Bound);
        Assert.NotNull(announced);
        if (RaisesConfigChanged(raiser))
        {
            Assert.Null(settled.Failure);
        }
        else
        {
            Assert.Same(announced, settled.Failure);
        }
    }

    // ================================================================ 4. subscribing and unsubscribing during delivery

    /// <summary>
    /// <b>Catches:</b> a fix that walks a live list of handlers rather than a snapshot, so a handler
    /// that unsubscribes itself mid-raise (a common one-shot pattern) shifts the list and the next
    /// subscriber is skipped, or the walk throws "collection was modified". Also catches the removal
    /// not taking effect for the next raise.
    /// </summary>
    [Theory]
    [MemberData(nameof(AllRaisers))]
    public void A_handler_that_unsubscribes_itself_and_throws_does_not_cost_the_next_subscriber_the_event(Raiser raiser)
    {
        using var h = Harness.Create();
        var selfCalls = 0;
        var nextCalls = 0;
        Action<object> self = null!;
        self = _ =>
        {
            selfCalls++;
            h.Unsubscribe(raiser, self);
            throw new InvalidOperationException("one-shot handler bug (bs-n80q test)");
        };
        h.Subscribe(raiser, self);
        h.Subscribe(raiser, _ => nextCalls++);

        h.Raise(raiser);
        Assert.Equal(1, selfCalls);
        Assert.Equal(1, nextCalls);

        h.Raise(raiser, second: true);
        Assert.Equal(1, selfCalls);
        Assert.Equal(2, nextCalls);
    }

    /// <summary>
    /// <b>Catches:</b> the same live-list walk when a handler adds a subscriber mid-raise (the walk
    /// throws "collection was modified" and the subscriber after the adder never runs), and a new
    /// subscription made during a raise being lost for the next one. Whether the new handler also sees
    /// the raise in progress is not asserted: the spec does not say (see report).
    /// </summary>
    [Theory]
    [MemberData(nameof(AllRaisers))]
    public void A_handler_that_subscribes_another_and_throws_does_not_cost_the_next_subscriber_the_event(Raiser raiser)
    {
        using var h = Harness.Create();
        var nextCalls = 0;
        var addedCalls = 0;
        var added = false;
        h.Subscribe(raiser, _ =>
        {
            if (!added)
            {
                added = true;
                h.Subscribe(raiser, _ => addedCalls++);
            }

            throw new InvalidOperationException("subscribing handler bug (bs-n80q test)");
        });
        h.Subscribe(raiser, _ => nextCalls++);

        h.Raise(raiser);
        Assert.Equal(1, nextCalls);
        var addedCallsAfterFirst = addedCalls;

        h.Raise(raiser, second: true);
        Assert.Equal(2, nextCalls);
        Assert.Equal(addedCallsAfterFirst + 1, addedCalls);
    }

    // ================================================================ 5. the production subscriber

    /// <summary>
    /// <b>Catches:</b> the consequence bs-n80q names -- <see cref="ConfigReloadHealthReporter"/>
    /// subscribed after a buggy handler never hears of the failure, so the user sees no sign that
    /// Bosun is ignoring their edit -- for every failure reason, including the
    /// <see cref="ConfigReloadFailureReason.Unexpected"/> path bs-qgz4 added. Uses the real reporter
    /// and the real <see cref="AppHealthService"/>, so what is asserted is what the banner would show.
    /// </summary>
    [Theory]
    [MemberData(nameof(FailureRaisers))]
    public void The_health_reporter_after_a_throwing_handler_still_shows_the_reload_failure(Raiser raiser)
    {
        using var h = Harness.Create();
        using var health = new AppHealthService(new FakeTimeProvider());
        h.Store.ConfigReloadFailed += (_, _) => throw new InvalidOperationException("earlier subscriber bug (bs-n80q test)");
        using var reporter = new ConfigReloadHealthReporter(h.Store, health, new CapturingLogger<ConfigReloadHealthReporter>());

        h.Raise(raiser);

        var issue = Assert.Single(health.Current.Issues, i => i.Code == HealthIssueCodes.ConfigReloadFailed);
        Assert.Equal(HealthLevel.Degraded, issue.Severity);
    }

    /// <summary>
    /// <b>Catches:</b> the other half -- the reporter after a throwing <c>ConfigChanged</c> handler never
    /// hears that the file loads again, so the reload-failure issue stays up although Bosun is using
    /// the file; on a hand-fixed reload (timer thread) and on a host-editor save (<c>AdoptSelfWrite</c>).
    /// </summary>
    [Theory]
    [InlineData(Raiser.ReloadSucceeded)]
    [InlineData(Raiser.SelfWriteAdopted)]
    public void The_health_reporter_after_a_throwing_handler_still_clears_the_issue_when_the_file_loads(Raiser raiser)
    {
        using var h = Harness.Create();
        using var health = new AppHealthService(new FakeTimeProvider());
        h.Store.ConfigChanged += (_, _) => throw new InvalidOperationException("earlier subscriber bug (bs-n80q test)");
        h.Store.ConfigReloadFailed += (_, _) => throw new InvalidOperationException("earlier subscriber bug (bs-n80q test)");
        using var reporter = new ConfigReloadHealthReporter(h.Store, health, new CapturingLogger<ConfigReloadHealthReporter>());

        h.Raise(Raiser.ParseFailed);
        Assert.Contains(health.Current.Issues, i => i.Code == HealthIssueCodes.ConfigReloadFailed);

        h.Raise(raiser);

        Assert.DoesNotContain(health.Current.Issues, i => i.Code == HealthIssueCodes.ConfigReloadFailed);
    }

    // ================================================================ 6. the host editor's save (bs-yyjw)

    public static TheoryData<string, string> WriterOpsByExceptionKind
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var op in new[] { "save", "delete" })
            {
                foreach (var kind in new[]
                         {
                             nameof(InvalidOperationException),
                             nameof(IOException),
                             nameof(UnauthorizedAccessException),
                             nameof(OperationCanceledException),
                         })
                {
                    data.Add(op, kind);
                }
            }

            return data;
        }
    }

    /// <summary>
    /// <b>Catches:</b> the bs-yyjw bug -- a <c>ConfigChanged</c> handler's exception propagating out of
    /// <c>SaveHostAsync</c>/<c>DeleteHostAsync</c> after the file was written, so the host editor
    /// reports a failed save that succeeded. The I/O and access kinds also catch a writer whose
    /// "could not write" catch covers <c>AdoptSelfWrite</c> (it would return a failure naming a write
    /// that happened), and the cancellation kind one that reports the save as cancelled.
    /// </summary>
    [Theory]
    [MemberData(nameof(WriterOpsByExceptionKind))]
    public async Task A_host_editor_save_reports_success_when_a_ConfigChanged_handler_throws(string op, string kind)
    {
        using var w = WriterHarness.Create(_tempDirectory);
        w.Store.ConfigChanged += (_, _) => throw MakeException(kind, $"{kind} from a handler (bs-yyjw test)");

        HostConfigWriteResult? result = null;
        var escaped = await Record.ExceptionAsync(async () => result = await w.RunAsync(op));

        Assert.Null(escaped);
        Assert.NotNull(result);
        AssertSucceeded(result!);
        var onDisk = ConfigParser.Parse(File.ReadAllText(w.ConfigPath), "hosts.toml");
        Assert.Equal(op == "save", onDisk.Hosts.ContainsKey(WriterHarness.NewHostKey));
        Assert.Equal(op == "save", onDisk.Hosts.ContainsKey("spare"));
    }

    /// <summary>
    /// <b>Catches:</b> a save whose throwing handler leaves the store on the old config (a guard placed
    /// around the state change instead of around the handlers), or stops the subscribers after it from
    /// hearing of the save -- so the fragment, the listener, and the health banner do not learn of the
    /// edit -- or logs the handler's failure zero or two times.
    /// </summary>
    [Theory]
    [InlineData("save")]
    [InlineData("delete")]
    public async Task After_a_save_with_a_throwing_handler_the_store_holds_the_new_config_and_later_handlers_heard_it(string op)
    {
        var logger = new CapturingLogger<HostConfigStore>();
        using var w = WriterHarness.Create(_tempDirectory, logger);
        var thrown = new InvalidOperationException("subscriber bug (bs-yyjw test)");
        var later = new List<BosunConfig>();
        w.Store.ConfigChanged += (_, _) => throw thrown;
        w.Store.ConfigChanged += (_, e) => later.Add(e.Config);

        var result = await w.RunAsync(op);

        AssertSucceeded(result);
        Assert.Equal(op == "save", w.Store.Current.Hosts.ContainsKey(WriterHarness.NewHostKey));
        Assert.Equal(op == "save", w.Store.Current.Hosts.ContainsKey("spare"));
        Assert.Same(w.Store.Current, Assert.Single(later));
        Assert.Equal(1, ErrorLogsOf(logger, thrown));
    }

    /// <summary>
    /// <b>Catches:</b> a throwing handler that leaves the self-write unrecognised -- the arming skipped
    /// or cleared on the error path -- so when the watcher catches up with Bosun's own write the store
    /// re-parses it and fires a second <c>ConfigChanged</c> (ADR-019's two-writer hazard), or records a
    /// failure for it.
    /// </summary>
    [Fact]
    public async Task After_a_save_with_a_throwing_handler_the_watchers_catch_up_is_recognised_as_the_self_write()
    {
        using var w = WriterHarness.Create(_tempDirectory);
        var throwerCalls = 0;
        var later = new List<BosunConfig>();
        var failures = new List<ConfigReloadFailedEventArgs>();
        w.Store.ConfigChanged += (_, _) =>
        {
            throwerCalls++;
            throw new InvalidOperationException("subscriber bug (bs-yyjw test)");
        };
        w.Store.ConfigChanged += (_, e) => later.Add(e.Config);
        w.Store.ConfigReloadFailed += (_, e) => failures.Add(e);

        AssertSucceeded(await w.RunAsync("save"));
        var afterWrite = w.Store.Current;

        w.Reader.Content = File.ReadAllText(w.ConfigPath);
        w.Watcher.RaiseChanged();
        w.Time.Advance(w.Options.DebounceDelay);

        Assert.Equal(1, throwerCalls);
        Assert.Single(later);
        Assert.Empty(failures);
        Assert.Same(afterWrite, w.Store.Current);
        Assert.Null((await w.Store.WaitForSettledStateAsync(CancellationToken.None).WaitAsync(Bound)).Failure);
    }

    /// <summary>
    /// <b>Catches:</b> a throwing handler on the first save that breaks the next one: the store left
    /// believing a reload is in flight (the second save waits forever), or a failure recorded for the
    /// handler's exception (the second save is refused). The second save is started while the
    /// watcher's notice of the first is still inside the debounce window, so it must genuinely wait for
    /// the settle and then be woken.
    /// </summary>
    [Fact]
    public async Task A_second_save_waiting_on_the_first_saves_catch_up_completes_when_handlers_throw()
    {
        using var w = WriterHarness.Create(_tempDirectory);
        var later = new List<BosunConfig>();
        w.Store.ConfigChanged += (_, _) => throw new InvalidOperationException("subscriber bug (bs-yyjw test)");
        w.Store.ConfigChanged += (_, e) =>
        {
            lock (later)
            {
                later.Add(e.Config);
            }
        };

        AssertSucceeded(await w.RunAsync("save"));

        w.Reader.Content = File.ReadAllText(w.ConfigPath);
        w.Watcher.RaiseChanged();
        var second = w.Writer.SaveHostAsync(WriterHarness.NewHost("second-host", "Q:"), HostSaveMode.Add);
        Assert.False(second.IsCompleted, "test precondition: the first save's catch-up is pending, so the second save must wait");

        w.Time.Advance(w.Options.DebounceDelay);
        var result = await second.WaitAsync(Bound);

        AssertSucceeded(result);
        Assert.True(w.Store.Current.Hosts.ContainsKey(WriterHarness.NewHostKey));
        Assert.True(w.Store.Current.Hosts.ContainsKey("second-host"));
        lock (later)
        {
            Assert.Equal(2, later.Count);
        }
    }

    // ================================================================ harnesses

    private sealed class Harness : IDisposable
    {
        private readonly Dictionary<Action<object>, (EventHandler<ConfigChangedEventArgs> Changed, EventHandler<ConfigReloadFailedEventArgs> Failed)> _wrappers = [];

        public required HostConfigStore Store { get; init; }
        public required FakeConfigFileReader Reader { get; init; }
        public required FakeConfigFileWatcher Watcher { get; init; }
        public required FakeTimeProvider Time { get; init; }
        public required HostConfigStoreOptions Options { get; init; }

        /// <summary>"ok", "missing" (the validator rejects the host), or "throw" (an Unexpected reload).</summary>
        public string IdentityMode { get; set; } = "ok";

        public TimeSpan WholeRetryWindow => Options.DebounceDelay + (Options.ReadRetryDelay * Options.MaxReadAttempts);

        public static Harness Create(ILogger? logger = null)
        {
            var options = new HostConfigStoreOptions();
            var reader = new FakeConfigFileReader { Content = ValidV1 };
            var watcher = new FakeConfigFileWatcher();
            var time = new FakeTimeProvider();
            Harness? harness = null;

            var store = HostConfigStore.Load(
                "hosts.toml",
                reader,
                watcher,
                time,
                _ => harness?.IdentityMode switch
                {
                    "missing" => false,
                    "throw" => throw new InvalidOperationException("identity check blew up (bs-n80q test)"),
                    _ => true,
                },
                options,
                logger: logger);

            harness = new Harness { Store = store, Reader = reader, Watcher = watcher, Time = time, Options = options };
            return harness;
        }

        public void Subscribe(Raiser raiser, Action<object> handler)
        {
            EventHandler<ConfigChangedEventArgs> changed = (_, e) => handler(e);
            EventHandler<ConfigReloadFailedEventArgs> failed = (_, e) => handler(e);
            _wrappers[handler] = (changed, failed);

            if (RaisesConfigChanged(raiser))
            {
                Store.ConfigChanged += changed;
            }
            else
            {
                Store.ConfigReloadFailed += failed;
            }
        }

        public void Unsubscribe(Raiser raiser, Action<object> handler)
        {
            var (changed, failed) = _wrappers[handler];
            if (RaisesConfigChanged(raiser))
            {
                Store.ConfigChanged -= changed;
            }
            else
            {
                Store.ConfigReloadFailed -= failed;
            }
        }

        /// <summary>Puts the fakes in the state that makes the next reload end the way
        /// <paramref name="raiser"/> names. <paramref name="second"/> picks content that differs from
        /// the first raise where a repeat would otherwise be identical.</summary>
        public void Arm(Raiser raiser, bool second = false)
        {
            IdentityMode = "ok";
            switch (raiser)
            {
                case Raiser.ReloadSucceeded:
                    Reader.Content = second ? ValidV1 : ValidV2;
                    break;
                case Raiser.ParseFailed:
                    Reader.Content = MalformedToml;
                    break;
                case Raiser.ValidationFailed:
                    Reader.Content = ValidV2;
                    IdentityMode = "missing";
                    break;
                case Raiser.ReadFailed:
                    for (var i = 0; i < Options.MaxReadAttempts; i++)
                    {
                        Reader.EnqueueThrow(new IOException("locked (bs-n80q test)"));
                    }

                    break;
                case Raiser.Unexpected:
                    Reader.Content = ValidV2;
                    IdentityMode = "throw";
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(raiser), raiser, "not a reload");
            }
        }

        /// <summary>Makes the store raise the event <paramref name="raiser"/> names, and asserts that
        /// nothing escaped to the raiser.</summary>
        public void Raise(Raiser raiser, bool second = false)
        {
            if (raiser == Raiser.SelfWriteAdopted)
            {
                var text = second ? ValidV1 : ValidV2;
                var config = ConfigParser.Parse(text, "hosts.toml");
                var escaped = Record.Exception(() => Store.AdoptSelfWrite(config, text));
                Assert.True(escaped is null, $"an exception escaped AdoptSelfWrite (in production: into the host editor's save): {escaped}");
                return;
            }

            Arm(raiser, second);
            Watcher.RaiseChanged();
            AdvanceAndAssertNothingEscaped(WholeRetryWindow);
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

    private sealed class WriterHarness : IDisposable
    {
        public const string NewHostKey = "new-host";

        public required HostConfigStore Store { get; init; }
        public required HostConfigWriter Writer { get; init; }
        public required FakeConfigFileReader Reader { get; init; }
        public required FakeConfigFileWatcher Watcher { get; init; }
        public required FakeTimeProvider Time { get; init; }
        public required HostConfigStoreOptions Options { get; init; }
        public required string ConfigPath { get; init; }

        public static WriterHarness Create(string tempDirectory, ILogger? logger = null)
        {
            Directory.CreateDirectory(tempDirectory);
            var configPath = Path.Combine(tempDirectory, "hosts.toml");
            File.WriteAllText(configPath, TwoHosts);

            var reader = new FakeConfigFileReader { Content = TwoHosts };
            var watcher = new FakeConfigFileWatcher();
            var time = new FakeTimeProvider();
            var options = new HostConfigStoreOptions();
            var store = HostConfigStore.Load("hosts.toml", reader, watcher, time, _ => true, options, logger: logger);
            var writer = new HostConfigWriter(configPath, store, _ => true, new RecordingDelayTimeProvider());

            return new WriterHarness
            {
                Store = store,
                Writer = writer,
                Reader = reader,
                Watcher = watcher,
                Time = time,
                Options = options,
                ConfigPath = configPath,
            };
        }

        public Task<HostConfigWriteResult> RunAsync(string op) => op switch
        {
            "save" => Writer.SaveHostAsync(NewHost(NewHostKey, "P:"), HostSaveMode.Add),
            "delete" => Writer.DeleteHostAsync("spare"),
            _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
        };

        public static HostConfig NewHost(string key, string drive) => new()
        {
            Key = key,
            DisplayName = $"New Host {key}",
            Hostname = $"{key}.example.internal",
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

        public void Dispose() => Store.Dispose();
    }
}
