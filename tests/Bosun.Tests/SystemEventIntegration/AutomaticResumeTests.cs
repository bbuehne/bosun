using Bosun.SystemEventIntegration;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.SessionMonitor.Fakes;
using Bosun.Tests.Supervisor.Support;
using Bosun.Tests.SystemEventIntegration.Fakes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;

namespace Bosun.Tests.SystemEventIntegration;

/// <summary>
/// bs-4gv / ADR-026: a wake with nobody at the machine sends <c>PBT_APMRESUMEAUTOMATIC</c> (0x12) and no
/// <c>PowerModes.Resume</c>, so <see cref="Win32SystemEventSource"/> also listens to the raw power
/// broadcasts and turns 0x12 into the same <see cref="ISystemEventSource.Resume"/>. One wake must
/// produce exactly one Resume whichever source reports first, decided on state rather than on timing.
/// </summary>
/// <remarks>
/// Everything runs through <see cref="FakeSystemEventRegistrar"/>: no test calls the real
/// <c>PowerRegisterSuspendResumeNotification</c>, changes power state, or touches a real mount.
/// </remarks>
public sealed class AutomaticResumeTests
{
    private const int PbtApmSuspend = 0x4;
    private const int PbtApmResumeCritical = 0x6;
    private const int PbtApmResumeSuspend = 0x7;
    private const int PbtApmResumeAutomatic = 0x12;

    private sealed class Harness
    {
        public Harness(ILogger<Win32SystemEventSource>? logger = null)
        {
            Registrar = new FakeSystemEventRegistrar();
            Source = new Win32SystemEventSource(
                Registrar, new FakeTimeProvider(), TimeSpan.FromMilliseconds(750), logger ?? NullLogger<Win32SystemEventSource>.Instance);
            Source.Suspend += (_, _) => Suspends++;
            Source.Resume += (_, _) => Resumes++;
            Source.Start();
        }

        public FakeSystemEventRegistrar Registrar { get; }

        public Win32SystemEventSource Source { get; }

        public int Suspends { get; private set; }

        public int Resumes { get; private set; }

        public void Sleep() => Registrar.RaisePowerModeChanged(PowerModes.Suspend);

        public void SystemEventsResume() => Registrar.RaisePowerModeChanged(PowerModes.Resume);

        public void AutomaticResume() => Registrar.RaisePowerBroadcast(PbtApmResumeAutomatic);
    }

    private sealed class ListLogger : ILogger<Win32SystemEventSource>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    // --------------------------------------------------------------------------------------
    // Registration lifetime
    // --------------------------------------------------------------------------------------

    [Fact]
    public void Start_registers_for_power_broadcasts_once_and_Dispose_unregisters_once()
    {
        var h = new Harness();
        h.Source.Start();

        Assert.Equal(1, h.Registrar.RegisterPowerBroadcastCalls);
        Assert.True(h.Registrar.IsPowerBroadcastRegistered);

        h.Source.Dispose();
        h.Source.Dispose();

        Assert.Equal(1, h.Registrar.UnregisterPowerBroadcastCalls);
        Assert.False(h.Registrar.IsPowerBroadcastRegistered);
    }

    [Fact]
    public void Dispose_without_Start_registers_and_unregisters_nothing()
    {
        var registrar = new FakeSystemEventRegistrar();
        var source = new Win32SystemEventSource(
            registrar, new FakeTimeProvider(), TimeSpan.FromMilliseconds(750), NullLogger<Win32SystemEventSource>.Instance);

        source.Dispose();

        Assert.Equal(0, registrar.RegisterPowerBroadcastCalls);
        Assert.Equal(0, registrar.UnregisterPowerBroadcastCalls);
    }

    // --------------------------------------------------------------------------------------
    // Acceptance 2: an automatic wake is noticed
    // --------------------------------------------------------------------------------------

    /// <summary><b>Protects:</b> the bug. A wake with no user input sends 0x12 and nothing else.
    /// <b>Catches:</b> a source that ignores 0x12 (the pre-fix behaviour), leaving Bosun suspended.
    /// Also covers "no Suspend seen first": the resume is forwarded anyway.</summary>
    [Fact]
    public void Automatic_resume_alone_raises_exactly_one_Resume()
    {
        var h = new Harness();
        h.Sleep();

        h.AutomaticResume();

        Assert.Equal(1, h.Resumes);
        Assert.Equal(1, h.Suspends);
    }

    [Fact]
    public void Automatic_resume_with_no_Suspend_seen_first_is_still_forwarded()
    {
        var h = new Harness();

        h.AutomaticResume();

        Assert.Equal(1, h.Resumes);
        Assert.Equal(0, h.Suspends);
    }

    // --------------------------------------------------------------------------------------
    // De-duplication: one Resume per wake, in either order
    // --------------------------------------------------------------------------------------

    /// <summary><b>Catches:</b> no de-duplication at all (two Resumes for one wake).</summary>
    [Fact]
    public void Automatic_resume_then_SystemEvents_resume_raises_exactly_one_Resume()
    {
        var h = new Harness();
        h.Sleep();

        h.AutomaticResume();
        h.SystemEventsResume();

        Assert.Equal(1, h.Resumes);
    }

    [Fact]
    public void SystemEvents_resume_then_automatic_resume_raises_exactly_one_Resume()
    {
        var h = new Harness();
        h.Sleep();

        h.SystemEventsResume();
        h.AutomaticResume();

        Assert.Equal(1, h.Resumes);
    }

    /// <summary>An unattended wake, and a user sitting down much later: the second report is a
    /// duplicate however long after it comes. Nothing here depends on a clock, which is the point of
    /// de-duplicating on state.</summary>
    [Fact]
    public void A_SystemEvents_resume_long_after_an_unattended_wake_is_still_a_duplicate()
    {
        var h = new Harness();
        h.Sleep();
        h.AutomaticResume();

        h.SystemEventsResume();

        Assert.Equal(1, h.Resumes);
    }

    [Fact]
    public void Every_cycle_gets_its_own_Resume_whatever_the_order_before()
    {
        var h = new Harness();

        h.Sleep();
        h.AutomaticResume();
        h.SystemEventsResume(); // cycle 1: auto first
        h.Sleep();
        h.SystemEventsResume();
        h.AutomaticResume(); // cycle 2: SystemEvents first
        h.Sleep();
        h.AutomaticResume(); // cycle 3: unattended, no SystemEvents resume at all
        h.Sleep();
        h.SystemEventsResume(); // cycle 4: callback lost, SystemEvents only

        Assert.Equal(4, h.Resumes);
        Assert.Equal(4, h.Suspends);
    }

    /// <summary>Only a resume that duplicates one from the OTHER source is dropped. Two
    /// <c>SystemEvents</c> resumes with no Suspend between them are both forwarded: the source cannot
    /// tell a duplicate from a second wake whose Suspend it missed (a critical-battery suspend sends
    /// none), and a spare resume costs one re-derivation while a dropped one leaves drives unchecked.</summary>
    [Fact]
    public void Two_SystemEvents_resumes_with_no_Suspend_between_are_both_forwarded()
    {
        var h = new Harness();

        h.SystemEventsResume();
        h.SystemEventsResume();

        Assert.Equal(2, h.Resumes);
    }

    [Fact]
    public void Two_automatic_resumes_with_no_Suspend_between_are_both_forwarded()
    {
        var h = new Harness();

        h.AutomaticResume();
        h.AutomaticResume();

        Assert.Equal(2, h.Resumes);
    }

    /// <summary>A memory left over from an unattended wake must not swallow the next cycle's real
    /// resume: a Suspend clears it.</summary>
    [Fact]
    public void A_Suspend_clears_the_duplicate_memory_so_the_next_cycle_is_not_swallowed()
    {
        var h = new Harness();
        h.Sleep();
        h.AutomaticResume(); // unattended wake; remembers "a SystemEvents duplicate may follow"
        Assert.Equal(1, h.Resumes);

        h.Sleep(); // never saw that duplicate
        h.SystemEventsResume(); // next wake, reported by SystemEvents alone

        Assert.Equal(2, h.Resumes);
    }

    [Fact]
    public void Both_orders_stay_at_one_Resume_when_the_two_reports_race_on_different_threads()
    {
        var h = new Harness();

        for (var cycle = 1; cycle <= 500; cycle++)
        {
            h.Sleep();
            Parallel.Invoke(h.AutomaticResume, h.SystemEventsResume);

            Assert.Equal(cycle, h.Resumes);
        }
    }

    // --------------------------------------------------------------------------------------
    // Acceptance 3: a second Suspend while already suspended
    // --------------------------------------------------------------------------------------

    /// <summary>Suspend is forwarded every time, unchanged: the supervisor treats a second one as
    /// harmless (see <c>DoubleSuspendTests</c>), and swallowing one could skip the unmount.</summary>
    [Fact]
    public void A_second_Suspend_while_suspended_is_forwarded_and_the_wake_still_yields_one_Resume()
    {
        var h = new Harness();

        h.Sleep();
        h.Sleep();
        h.AutomaticResume();
        h.SystemEventsResume();

        Assert.Equal(2, h.Suspends);
        Assert.Equal(1, h.Resumes);
    }

    // --------------------------------------------------------------------------------------
    // Everything else the callback says is ignored
    // --------------------------------------------------------------------------------------

    [Theory]
    [InlineData(PbtApmSuspend)] // the broadcast's own suspend: Suspend stays SystemEvents-only
    [InlineData(PbtApmResumeCritical)]
    [InlineData(PbtApmResumeSuspend)] // SystemEvents already reports this one
    [InlineData(0)]
    [InlineData(0x13)]
    [InlineData(-1)]
    public void Broadcast_values_other_than_automatic_resume_do_nothing(int powerBroadcastType)
    {
        var h = new Harness();

        h.Registrar.RaisePowerBroadcast(powerBroadcastType);

        Assert.Equal(0, h.Resumes);
        Assert.Equal(0, h.Suspends);
    }

    /// <summary>An ignored value must not arm the de-duplication memory: the SystemEvents resume that
    /// follows is the only report of that wake and has to be forwarded.</summary>
    [Fact]
    public void An_ignored_broadcast_does_not_make_the_next_SystemEvents_resume_a_duplicate()
    {
        var h = new Harness();
        h.Sleep();

        h.Registrar.RaisePowerBroadcast(PbtApmResumeSuspend);
        h.SystemEventsResume();

        Assert.Equal(1, h.Resumes);
    }

    // --------------------------------------------------------------------------------------
    // Registration failure
    // --------------------------------------------------------------------------------------

    /// <summary>Bosun must start, and suspend and resume must keep working, when Windows refuses the
    /// registration; the refusal is logged.</summary>
    [Fact]
    public void A_failed_registration_is_logged_and_SystemEvents_alone_still_drives_suspend_and_resume()
    {
        var logger = new ListLogger();
        var registrar = new FakeSystemEventRegistrar { PowerBroadcastRegistrationFailure = "error 87: the parameter is incorrect" };
        var source = new Win32SystemEventSource(registrar, new FakeTimeProvider(), TimeSpan.FromMilliseconds(750), logger);
        var suspends = 0;
        var resumes = 0;
        source.Suspend += (_, _) => suspends++;
        source.Resume += (_, _) => resumes++;

        source.Start();
        registrar.RaisePowerModeChanged(PowerModes.Suspend);
        registrar.RaisePowerModeChanged(PowerModes.Resume);
        source.Dispose();

        Assert.Equal(1, registrar.AddPowerModeChangedCalls);
        Assert.Equal(1, suspends);
        Assert.Equal(1, resumes);
        Assert.Equal(0, registrar.UnregisterPowerBroadcastCalls);
        Assert.Contains(
            logger.Entries,
            e => e.Level == LogLevel.Warning && e.Message.Contains("error 87", StringComparison.Ordinal));
    }

    // --------------------------------------------------------------------------------------
    // Through the adapter, into the supervisor
    // --------------------------------------------------------------------------------------

    [Fact]
    public void An_automatic_wake_reaches_the_supervisor_as_exactly_one_ResumeAsync()
    {
        var registrar = new FakeSystemEventRegistrar();
        var source = new Win32SystemEventSource(
            registrar, new FakeTimeProvider(), TimeSpan.FromMilliseconds(750), NullLogger<Win32SystemEventSource>.Instance);
        var supervisor = new FakeMountSupervisor();
        var configStore = new FakeHostConfigStore(HostFixtures.Build(HostFixtures.Global()));
        using var adapter = new SystemEventSupervisorAdapter(
            source, supervisor, configStore, new FakeTimeProvider(), NullLogger<SystemEventSupervisorAdapter>.Instance);
        source.Start();

        registrar.RaisePowerBroadcast(PbtApmResumeAutomatic);
        registrar.RaisePowerModeChanged(PowerModes.Resume);

        Assert.Single(supervisor.ResumeCalls);
        Assert.Empty(supervisor.SuspendCalls);
    }
}
