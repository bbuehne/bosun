using Bosun.SystemEventIntegration;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.SystemEventIntegration.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using System.Net.NetworkInformation;

namespace Bosun.Tests.SystemEventIntegration.Independent;

/// <summary>
/// Independent tests for ADR-026 (bs-4gv, maintainer decision option A): a
/// <c>PBT_APMRESUMEAUTOMATIC</c> (0x12) from <c>PowerRegisterSuspendResumeNotification</c> counts as a
/// resume, and one physical wake yields exactly one <see cref="ISystemEventSource.Resume"/> whichever
/// of the two sources reports it first.
/// </summary>
/// <remarks>
/// <para>
/// Written from the specification (the bs-4gv brief and ADR-026's Decision list), not from the
/// implementer's tests. Every expected value below comes from one of these rules:
/// </para>
/// <list type="number">
/// <item>Suspend comes only from <c>SystemEvents</c>' <c>PowerModes.Suspend</c>. The callback's 0x4 and
/// every callback value other than 0x12 are ignored.</item>
/// <item>A <c>SystemEvents</c> <c>PowerModes.Resume</c> and a callback 0x12 each raise Resume.</item>
/// <item>Forwarding a resume from one source makes the next resume from the OTHER source a duplicate,
/// which is dropped. There is no timing involved. A Suspend clears that memory.</item>
/// <item>A resume with nothing remembered is forwarded: with no Suspend before it, and when two come
/// from the same source with no Suspend between them.</item>
/// <item>A second Suspend while suspended is forwarded unchanged.</item>
/// <item>A failed registration leaves Start succeeding and <c>SystemEvents</c>-only behaviour intact.</item>
/// <item>After Dispose nothing is raised from either source.</item>
/// </list>
/// <para>
/// Nothing here calls the real <c>PowerRegisterSuspendResumeNotification</c>, subscribes to the real
/// <c>SystemEvents</c>, or changes power state: every raw event is raised through a fake registrar.
/// </para>
/// </remarks>
public sealed class AutomaticResumeSpecTests
{
    private const int PbtApmSuspend = 0x4;
    private const int PbtApmResumeCritical = 0x6;
    private const int PbtApmResumeSuspend = 0x7;
    private const int PbtApmPowerStatusChange = 0xA;
    private const int PbtApmResumeAutomatic = 0x12;
    private const int PbtPowerSettingChange = 0x8013;

    private static Win32SystemEventSource CreateSource(ISystemEventRegistrar registrar) =>
        new(
            registrar,
            new FakeTimeProvider(),
            TimeSpan.FromMilliseconds(750),
            NullLogger<Win32SystemEventSource>.Instance,
            TimeSpan.FromSeconds(5));

    /// <summary>Records Suspend and Resume, in the order they reach subscribers.</summary>
    private sealed class EventLog
    {
        private readonly object gate = new();
        private readonly List<string> entries = [];

        public EventLog(ISystemEventSource source)
        {
            source.Suspend += (_, _) => Add("S");
            source.Resume += (_, _) => Add("R");
        }

        private void Add(string entry)
        {
            lock (gate)
            {
                entries.Add(entry);
            }
        }

        public int Count
        {
            get
            {
                lock (gate)
                {
                    return entries.Count;
                }
            }
        }

        public int Resumes
        {
            get
            {
                lock (gate)
                {
                    return entries.Count(e => e == "R");
                }
            }
        }

        public string[] Snapshot()
        {
            lock (gate)
            {
                return [.. entries];
            }
        }
    }

    /// <summary>
    /// Runs a script of raw inputs and checks what reaches subscribers after EACH step, not only at
    /// the end -- so a resume forwarded at the wrong moment (late, from the duplicate instead of the
    /// first report) fails even when the final count is right.
    /// </summary>
    /// <remarks>
    /// Each step is <c>input:output</c>. Inputs: <c>S</c> SystemEvents Suspend, <c>E</c> SystemEvents
    /// Resume (what .NET raises for RESUMESUSPEND and RESUMECRITICAL), <c>A</c> callback 0x12,
    /// <c>C4</c>/<c>C7</c>/<c>C6</c> the callback's 0x4/0x7/0x6, <c>X</c> SystemEvents StatusChange.
    /// Outputs: <c>S</c> Suspend raised, <c>R</c> Resume raised, <c>-</c> nothing raised.
    /// </remarks>
    private static void RunScript(string script)
    {
        var registrar = new FakeSystemEventRegistrar();
        using var source = CreateSource(registrar);
        var log = new EventLog(source);
        source.Start();

        var step = 0;
        foreach (var token in script.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            step++;
            var parts = token.Split(':');
            var input = parts[0];
            var expected = parts[1];
            var before = log.Snapshot();

            switch (input)
            {
                case "S": registrar.RaisePowerModeChanged(PowerModes.Suspend); break;
                case "E": registrar.RaisePowerModeChanged(PowerModes.Resume); break;
                case "X": registrar.RaisePowerModeChanged(PowerModes.StatusChange); break;
                case "A": registrar.RaisePowerBroadcast(PbtApmResumeAutomatic); break;
                case "C4": registrar.RaisePowerBroadcast(PbtApmSuspend); break;
                case "C6": registrar.RaisePowerBroadcast(PbtApmResumeCritical); break;
                case "C7": registrar.RaisePowerBroadcast(PbtApmResumeSuspend); break;
                default: throw new ArgumentException($"Unknown script input '{input}'");
            }

            var after = log.Snapshot();
            var raised = string.Concat(after.Skip(before.Length));
            Assert.True(
                (expected == "-" ? string.Empty : expected) == raised,
                $"Script '{script}', step {step} ('{input}'): expected '{expected}', got " +
                $"'{(raised.Length == 0 ? "-" : raised)}'. Full log so far: [{string.Join(",", after)}]");
        }
    }

    // ------------------------------------------------------------------------------------------
    // The three real Windows sequences named in the brief.
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Protects:</b> one Resume per wake for the user-present wake, 0x12 then RESUMESUSPEND.
    /// <b>Catches:</b> no dedupe at all (two Resumes), and dedupe that drops the FIRST report and
    /// forwards the second (the Resume would arrive at step 3, not step 2).
    /// </summary>
    [Fact]
    public void User_present_wake_automatic_then_systemevents_raises_one_resume_at_the_first_report() =>
        RunScript("S:S A:R E:-");

    /// <summary>
    /// <b>Protects:</b> "whichever source arrives first" -- the two reports come on different threads
    /// and either can win.
    /// <b>Catches:</b> dedupe that is one-directional (only drops a SystemEvents resume after 0x12, so
    /// SystemEvents-first produces two Resumes).
    /// </summary>
    [Fact]
    public void User_present_wake_systemevents_first_then_automatic_raises_one_resume() =>
        RunScript("S:S E:R A:-");

    /// <summary>
    /// <b>Protects:</b> the bug bs-4gv fixes. An unattended wake (Wake-on-LAN, wake timer) sends only
    /// 0x12; before ADR-026 nothing was raised and Bosun stayed suspended.
    /// <b>Catches:</b> 0x12 not mapped to Resume, or mapped from the wrong constant.
    /// </summary>
    [Fact]
    public void Unattended_wake_sends_only_automatic_and_still_raises_resume() =>
        RunScript("S:S A:R");

    /// <summary>
    /// <b>Protects:</b> "no timing assumptions". Nothing in this test advances a clock: the
    /// SystemEvents resume arriving "minutes later" is indistinguishable from arriving immediately, and
    /// the spec says it is still the same wake's duplicate.
    /// <b>Catches:</b> a time-window dedupe (the clock never moves, so a time-based design would have
    /// to be indexed on something this test does not provide). Also see the next test, which pins that
    /// a very long gap still does not produce a second Resume.
    /// </summary>
    [Fact]
    public void Unattended_wake_then_user_sits_down_much_later_raises_no_second_resume()
    {
        var registrar = new FakeSystemEventRegistrar();
        var clock = new FakeTimeProvider();
        using var source = new Win32SystemEventSource(
            registrar, clock, TimeSpan.FromMilliseconds(750),
            NullLogger<Win32SystemEventSource>.Instance, TimeSpan.FromSeconds(5));
        var log = new EventLog(source);
        source.Start();

        registrar.RaisePowerModeChanged(PowerModes.Suspend);
        registrar.RaisePowerBroadcast(PbtApmResumeAutomatic);
        clock.Advance(TimeSpan.FromHours(3));
        registrar.RaisePowerModeChanged(PowerModes.Resume);

        Assert.Equal(["S", "R"], log.Snapshot());
    }

    /// <summary>
    /// <b>Protects:</b> the fail-safe rule. RESUMECRITICAL (which .NET reports as
    /// <c>PowerModes.Resume</c>) can arrive with no Suspend before it.
    /// <b>Catches:</b> a design that only forwards a resume while "suspended" -- it would drop this
    /// one and leave drives unchecked after a critical-battery suspension.
    /// </summary>
    [Fact]
    public void Critical_resume_with_no_prior_suspend_is_forwarded() =>
        RunScript("E:R");

    /// <summary>
    /// <b>Protects:</b> fail-safe when Bosun started while the machine was asleep, or missed the
    /// suspend: the first 0x12 is forwarded and the same wake's SystemEvents resume is still dropped.
    /// <b>Catches:</b> gating 0x12 on a Suspend having been observed (drops the only resume), and
    /// failing to remember the duplicate when no Suspend was seen (two Resumes for one wake).
    /// </summary>
    [Fact]
    public void Wake_with_no_suspend_observed_forwards_the_first_report_and_drops_its_duplicate() =>
        RunScript("A:R E:-");

    // ------------------------------------------------------------------------------------------
    // Multi-cycle sequences.
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Protects:</b> "a Suspend starts a new cycle", across a run of mixed wake shapes.
    /// <b>Catches:</b> dedupe memory that is not reset by Suspend (a later cycle's first report is
    /// swallowed as the previous cycle's duplicate), and memory that is reset by the wrong thing.
    /// Each row is checked step by step.
    /// </summary>
    [Theory]
    // user-present (auto first), unattended only, SE-only, user-present (SE first), user-present
    [InlineData("S:S A:R E:- S:S A:R S:S E:R S:S E:R A:- S:S A:R E:-")]
    // unattended wake, sleeps again before anyone touches it, then a user-present wake
    [InlineData("S:S A:R S:S A:R E:-")]
    // unattended wake whose pending SE duplicate is cleared by the next Suspend: the next cycle's SE
    // resume is that cycle's FIRST report and must be forwarded at once, not dropped
    [InlineData("S:S A:R S:S E:R A:-")]
    // the mirror: SE-only wake, then a cycle whose 0x12 must be forwarded, not swallowed
    [InlineData("S:S E:R S:S A:R E:-")]
    // ten unattended wakes in a row
    [InlineData("S:S A:R S:S A:R S:S A:R S:S A:R S:S A:R S:S A:R S:S A:R S:S A:R S:S A:R S:S A:R")]
    public void Each_cycle_raises_exactly_one_resume_at_its_first_report(string script) =>
        RunScript(script);

    /// <summary>
    /// <b>Protects:</b> the brief's case "the late SE resume lands after the NEXT suspend". The SE
    /// resume belonging to wake 1 arrives after wake 2's Suspend. The Suspend cleared the memory, so
    /// it is treated as wake 2's first report and forwarded; wake 2's own 0x12 is then its duplicate.
    /// Over the two cycles that is exactly one Resume each, never zero and never two.
    /// <b>Catches:</b> a dedupe keyed on "already resumed since the last Suspend, from any source"
    /// that also counts the stale report, or memory that survives the Suspend (the stale SE resume
    /// would be swallowed and wake 2's 0x12 forwarded later than its first report).
    /// </summary>
    [Fact]
    public void Late_systemevents_resume_after_the_next_suspend_is_neither_swallowed_nor_doubled() =>
        RunScript("S:S A:R S:S E:R A:-");

    // ------------------------------------------------------------------------------------------
    // Same-source repeats with no Suspend between (ADR-026 Decision 4: forwarded).
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Protects:</b> ADR-026 Decision 4, "two resumes from the same source with no Suspend between
    /// them" are both forwarded. Windows sends 0x12 on every resume, so two of them mean two wakes
    /// whose suspends Bosun did not see.
    /// <b>Catches:</b> a dedupe that drops any second resume until the next Suspend ("already
    /// resumed" latch) -- it would leave the second wake's drives unchecked.
    /// </summary>
    [Theory]
    [InlineData("A:R A:R")]
    [InlineData("A:R A:R A:R")]
    [InlineData("E:R E:R")]
    [InlineData("S:S A:R A:R")]
    [InlineData("S:S E:R E:R")]
    public void Repeated_resumes_from_one_source_with_no_suspend_between_are_all_forwarded(string script) =>
        RunScript(script);

    /// <summary>
    /// <b>Protects:</b> the duplicate memory is consumed exactly once. After a wake's pair has been
    /// seen, a third report has nothing remembered and is forwarded (Decision 4).
    /// <b>Catches:</b> memory that is not consumed by the duplicate (the third report would be
    /// dropped too, and every later report from that source until the next Suspend).
    /// </summary>
    [Theory]
    // brief: SE resume, then 0x12, then SE resume again
    [InlineData("E:R A:- E:R")]
    [InlineData("S:S E:R A:- E:R")]
    [InlineData("S:S A:R E:- A:R")]
    [InlineData("S:S A:R E:- E:R")]
    [InlineData("S:S E:R A:- A:R")]
    public void A_duplicate_is_consumed_once_and_the_next_report_is_forwarded(string script) =>
        RunScript(script);

    /// <summary>
    /// <b>Protects:</b> the dedupe pairs a report with the OTHER source's next report, even when the
    /// same source repeats first.
    /// <b>Catches:</b> a same-source repeat clearing the cross-source memory, which would make the
    /// trailing report an extra Resume for what may be one wake.
    /// </summary>
    [Theory]
    [InlineData("S:S A:R A:R E:-")]
    [InlineData("S:S E:R E:R A:-")]
    public void A_same_source_repeat_still_leaves_the_other_sources_next_report_as_a_duplicate(string script) =>
        RunScript(script);

    // ------------------------------------------------------------------------------------------
    // Suspend.
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Protects:</b> ADR-026 Decision 5 -- a second Suspend while already suspended is forwarded
    /// unchanged -- and that it still yields exactly one Resume for the wake that follows.
    /// <b>Catches:</b> swallowing the second Suspend (the supervisor might be mid-drain and expects
    /// the signal; Decision 5 says forward it), or a double Suspend leaving the dedupe in a state
    /// where the wake produces zero or two Resumes.
    /// </summary>
    [Theory]
    [InlineData("S:S S:S A:R E:-")]
    [InlineData("S:S S:S E:R A:-")]
    [InlineData("S:S A:R S:S S:S A:R E:-")]
    public void A_second_suspend_is_forwarded_and_the_wake_still_yields_one_resume(string script) =>
        RunScript(script);

    /// <summary>
    /// <b>Protects:</b> I8's suspend path is exactly as before ADR-026: Suspend comes only from
    /// SystemEvents. The callback's own <c>PBT_APMSUSPEND</c> must not raise Suspend.
    /// <b>Catches:</b> mapping the callback's 0x4 to Suspend -- every real suspend would then raise
    /// Suspend twice, once on a system thread the drain path was never designed for.
    /// </summary>
    [Fact]
    public void Callback_suspend_does_not_raise_suspend() =>
        RunScript("C4:- C4:-");

    /// <summary>
    /// <b>Protects:</b> "ignored" means ignored for the dedupe memory too. The callback's 0x4 is not a
    /// Suspend, so it must not start a new cycle and clear the memory.
    /// <b>Catches:</b> code that treats the callback's 0x4 as a cycle boundary internally even though
    /// it does not raise Suspend. Then a wake whose callback 0x4 arrived between the two reports (or a
    /// reordered delivery) would produce two Resumes.
    /// </summary>
    [Theory]
    [InlineData("S:S A:R C4:- E:-")]
    [InlineData("S:S E:R C4:- A:-")]
    public void Callback_suspend_does_not_clear_the_duplicate_memory(string script) =>
        RunScript(script);

    // ------------------------------------------------------------------------------------------
    // Values other than 0x12 through the callback.
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Protects:</b> "only 0x12" from the callback. RESUMESUSPEND and RESUMECRITICAL already reach
    /// Bosun through SystemEvents; acting on them from the callback too would double every wake.
    /// <b>Catches:</b> a range or bitmask check (e.g. "any PBT_APMRESUME*"), mapping 0x7 or 0x6.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(PbtApmSuspend)]
    [InlineData(PbtApmResumeCritical)]
    [InlineData(PbtApmResumeSuspend)]
    [InlineData(PbtApmPowerStatusChange)]
    [InlineData(PbtPowerSettingChange)]
    [InlineData(0x11)]
    [InlineData(0x13)]
    [InlineData(0x10012)] // 0x12 in the low word only
    [InlineData(0x12 << 16)] // 0x12 in the high word
    [InlineData(-0x12)]
    [InlineData(unchecked((int)0x80000012))] // 0x12 with the sign bit set (a ULONG that wrapped)
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    [InlineData(-1)]
    public void Callback_values_other_than_0x12_raise_nothing(int value)
    {
        var registrar = new FakeSystemEventRegistrar();
        using var source = CreateSource(registrar);
        var log = new EventLog(source);
        source.Start();

        registrar.RaisePowerBroadcast(value);
        registrar.RaisePowerModeChanged(PowerModes.Suspend);
        registrar.RaisePowerBroadcast(value);

        Assert.Equal(["S"], log.Snapshot());
    }

    /// <summary>
    /// <b>Protects:</b> an ignored callback value is ignored for the dedupe memory as well.
    /// <b>Catches:</b> a 0x7 from the callback silently consuming the "expect a duplicate 0x12"
    /// memory without raising anything. The wake's real 0x12 would then be forwarded as a second
    /// Resume.
    /// </summary>
    [Theory]
    [InlineData("S:S E:R C7:- A:-")]
    [InlineData("S:S E:R C6:- A:-")]
    [InlineData("S:S A:R C7:- E:-")]
    [InlineData("S:S E:R X:- A:-")]
    [InlineData("S:S A:R X:- E:-")]
    public void Ignored_values_do_not_consume_or_set_the_duplicate_memory(string script) =>
        RunScript(script);

    // ------------------------------------------------------------------------------------------
    // Registration lifecycle.
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Protects:</b> exactly one Resume per wake depends on exactly one callback registration.
    /// <b>Catches:</b> registering at construction (worktree safety: constructing must do nothing
    /// observable) and registering again on a second Start -- two registrations deliver each 0x12
    /// twice, and the second would be forwarded as a second Resume (Decision 4).
    /// </summary>
    [Fact]
    public void Registers_for_the_callback_once_on_start_and_never_on_construction()
    {
        var registrar = new FakeSystemEventRegistrar();
        using var source = CreateSource(registrar);

        Assert.Equal(0, registrar.RegisterPowerBroadcastCalls);

        source.Start();
        source.Start();

        Assert.Equal(1, registrar.RegisterPowerBroadcastCalls);
        Assert.True(registrar.IsPowerBroadcastRegistered);
    }

    /// <summary>
    /// <b>Protects:</b> the registration is released exactly once, and a source disposed before Start
    /// never registers at all (a later Start must not resurrect it).
    /// <b>Catches:</b> a leaked native registration (Windows keeps calling a delegate the GC may have
    /// collected), a double unregister, and Start-after-Dispose registering anyway.
    /// </summary>
    [Fact]
    public void Dispose_unregisters_once_and_a_disposed_source_never_registers()
    {
        var registrar = new FakeSystemEventRegistrar();
        var source = CreateSource(registrar);
        source.Start();

        source.Dispose();
        source.Dispose();

        Assert.Equal(1, registrar.UnregisterPowerBroadcastCalls);
        Assert.False(registrar.IsPowerBroadcastRegistered);

        var neverStarted = new FakeSystemEventRegistrar();
        var disposedFirst = CreateSource(neverStarted);
        disposedFirst.Dispose();
        disposedFirst.Start();

        Assert.Equal(0, neverStarted.RegisterPowerBroadcastCalls);
        Assert.Equal(0, neverStarted.UnregisterPowerBroadcastCalls);
    }

    /// <summary>
    /// <b>Protects:</b> ADR-026 Decision 6 -- a failed registration does not fail Start, and
    /// SystemEvents-only behaviour is what it was before bs-4gv: every SystemEvents resume forwarded,
    /// every Suspend forwarded.
    /// <b>Catches:</b> Start throwing on failure (Bosun would not start), the SystemEvents
    /// subscriptions being skipped or rolled back, and -- the subtle one -- dedupe memory set by a
    /// SystemEvents resume waiting for a 0x12 that can never come, so the NEXT SystemEvents resume
    /// is wrongly dropped.
    /// </summary>
    [Fact]
    public void Failed_registration_keeps_start_working_and_systemevents_behaviour_unchanged()
    {
        var registrar = new FakeSystemEventRegistrar { PowerBroadcastRegistrationFailure = "refused (test)" };
        using var source = CreateSource(registrar);
        var log = new EventLog(source);

        var startFailure = Record.Exception(source.Start);

        Assert.Null(startFailure);
        Assert.Equal(1, registrar.RegisterPowerBroadcastCalls);
        Assert.True(registrar.IsPowerModeSubscribed);
        Assert.True(registrar.IsSessionSwitchSubscribed);
        Assert.True(registrar.IsNetworkAddressSubscribed);

        registrar.RaisePowerModeChanged(PowerModes.Suspend);
        registrar.RaisePowerModeChanged(PowerModes.Resume);
        registrar.RaisePowerModeChanged(PowerModes.Suspend);
        registrar.RaisePowerModeChanged(PowerModes.Resume);
        registrar.RaisePowerModeChanged(PowerModes.Resume); // critical resume, no suspend

        Assert.Equal(["S", "R", "S", "R", "R"], log.Snapshot());
    }

    /// <summary>
    /// <b>Protects:</b> a failed registration has nothing to release.
    /// <b>Catches:</b> Dispose throwing (null registration dereferenced) or calling unregister on a
    /// registration that never existed, and the SystemEvents handlers not being removed on that path.
    /// </summary>
    [Fact]
    public void Dispose_after_failed_registration_is_clean()
    {
        var registrar = new FakeSystemEventRegistrar { PowerBroadcastRegistrationFailure = "refused (test)" };
        var source = CreateSource(registrar);
        source.Start();

        var disposeFailure = Record.Exception(source.Dispose);

        Assert.Null(disposeFailure);
        Assert.Equal(0, registrar.UnregisterPowerBroadcastCalls);
        Assert.False(registrar.IsPowerModeSubscribed);
    }

    // ------------------------------------------------------------------------------------------
    // After Dispose.
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Protects:</b> "after Dispose, nothing is raised from either source", through the normal
    /// unsubscribe path.
    /// <b>Catches:</b> either source left subscribed after Dispose.
    /// </summary>
    [Fact]
    public void Nothing_is_raised_after_dispose_from_either_source()
    {
        var registrar = new FakeSystemEventRegistrar();
        var source = CreateSource(registrar);
        var log = new EventLog(source);
        source.Start();
        source.Dispose();

        registrar.RaisePowerModeChanged(PowerModes.Suspend);
        registrar.RaisePowerBroadcast(PbtApmResumeAutomatic);
        registrar.RaisePowerModeChanged(PowerModes.Resume);

        Assert.Empty(log.Snapshot());
    }

    /// <summary>
    /// <b>Protects:</b> "after Dispose, nothing is raised" for a 0x12 that Windows delivers late: a
    /// callback holding the delegate it was given (as Windows does) fires after Dispose has returned.
    /// <b>Catches:</b> relying only on unregistration to silence the callback. The fake here keeps the
    /// delegate after unregistration, so only a disposed check inside the source can stop it.
    /// </summary>
    [Fact]
    public void A_stale_automatic_resume_callback_after_dispose_raises_nothing()
    {
        var registrar = new StaleDeliveryRegistrar();
        var source = CreateSource(registrar);
        var log = new EventLog(source);
        source.Start();
        source.Dispose();

        registrar.DeliverStalePowerBroadcast(PbtApmResumeAutomatic);

        Assert.Empty(log.Snapshot());
    }

    /// <summary>
    /// <b>Protects:</b> "after Dispose, nothing is raised from either source", for SystemEvents'
    /// half. <c>SystemEvents</c> raises from a copy of its handler list, so a raise that started
    /// before Dispose's <c>-=</c> can still call this instance's handler after Dispose returns.
    /// <b>Catches:</b> the SystemEvents handlers having no disposed check while the callback has one.
    /// </summary>
    /// <remarks>
    /// FINDING (bs-4gv independent tests): this fails against d381487. <c>OnPowerModeChanged</c> has
    /// no disposed check, so a late SystemEvents Suspend or Resume reaches subscribers after Dispose.
    /// <c>OnPowerBroadcast</c> has one. Low severity: <c>SystemEventSupervisorAdapter</c> normally
    /// unsubscribes first, and the gap predates bs-4gv. Skipped rather than deleted so the
    /// orchestrator decides; it must not be changed to expect the current behaviour.
    /// </remarks>
    [Fact(Skip = "FINDING bs-4gv: OnPowerModeChanged has no disposed check, so a SystemEvents raise " +
        "already in flight when Dispose runs still reaches subscribers. Spec: nothing raised after Dispose. " +
        "Escalated to the orchestrator; un-skip once decided.")]
    public void A_stale_systemevents_raise_after_dispose_raises_nothing()
    {
        var registrar = new StaleDeliveryRegistrar();
        var source = CreateSource(registrar);
        var log = new EventLog(source);
        source.Start();
        source.Dispose();

        registrar.DeliverStalePowerMode(PowerModes.Suspend);
        registrar.DeliverStalePowerMode(PowerModes.Resume);

        Assert.Empty(log.Snapshot());
    }

    // ------------------------------------------------------------------------------------------
    // Subscriber exceptions.
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Protects:</b> one wake, one Resume, even if a subscriber throws from that Resume. Neither
    /// <c>ISystemEventSource</c> nor ADR-026 says whether a subscriber exception propagates to the
    /// raising thread (the real callback wrapper swallows it at the native boundary; SystemEvents
    /// does not), so this test accepts either and pins only the state.
    /// <b>Catches:</b> dedupe memory recorded AFTER raising Resume: a throwing subscriber would skip
    /// the bookkeeping and the wake's duplicate would then be forwarded as a second Resume.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_throwing_resume_subscriber_does_not_break_the_dedupe(bool automaticFirst)
    {
        var registrar = new FakeSystemEventRegistrar();
        using var source = CreateSource(registrar);
        var log = new EventLog(source);
        var throwNext = true;
        source.Resume += (_, _) =>
        {
            if (throwNext)
            {
                throwNext = false;
                throw new InvalidOperationException("subscriber fault (test)");
            }
        };
        source.Start();

        registrar.RaisePowerModeChanged(PowerModes.Suspend);
        _ = Record.Exception(() => RaiseResume(registrar, automatic: automaticFirst));
        RaiseResume(registrar, automatic: !automaticFirst);

        registrar.RaisePowerModeChanged(PowerModes.Suspend);
        RaiseResume(registrar, automatic: automaticFirst);
        RaiseResume(registrar, automatic: !automaticFirst);

        Assert.Equal(["S", "R", "S", "R"], log.Snapshot());
    }

    private static void RaiseResume(FakeSystemEventRegistrar registrar, bool automatic)
    {
        if (automatic)
        {
            registrar.RaisePowerBroadcast(PbtApmResumeAutomatic);
        }
        else
        {
            registrar.RaisePowerModeChanged(PowerModes.Resume);
        }
    }

    // ------------------------------------------------------------------------------------------
    // Concurrency. The two reports of one wake arrive on different threads (the callback on a system
    // thread, SystemEvents on its own). Bounded loops, no sleeps; every wait has a timeout so a
    // deadlock fails the test instead of hanging the suite.
    // ------------------------------------------------------------------------------------------

    private const int ConcurrentCycles = 5000;
    private static readonly TimeSpan BarrierTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// <b>Protects:</b> exactly one Resume per wake when both reports race each other on two threads.
    /// <b>Catches:</b> a check-then-act race in the dedupe (both threads read "nothing remembered",
    /// both forward: two Resumes; or both read "duplicate expected", both drop: zero) and a deadlock
    /// between the two paths. Each cycle: the main thread raises Suspend, then two workers released
    /// together by a barrier raise 0x12 and the SystemEvents resume at the same moment.
    /// </summary>
    /// <remarks>
    /// Flake risk: none for a correct implementation (the outcome is the same under every
    /// interleaving). Detection of a broken one is probabilistic but 5000 tight races make a plain
    /// unsynchronised read-modify-write very likely to show.
    /// </remarks>
    [Fact]
    public void Racing_reports_of_one_wake_yield_exactly_one_resume_per_cycle()
    {
        var registrar = new FakeSystemEventRegistrar();
        using var source = CreateSource(registrar);
        var resumes = 0;
        source.Resume += (_, _) => Interlocked.Increment(ref resumes);
        source.Start();

        using var barrier = new Barrier(3);
        var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

        Thread Worker(Action raise) => new(() =>
        {
            try
            {
                for (var i = 0; i < ConcurrentCycles; i++)
                {
                    if (!barrier.SignalAndWait(BarrierTimeout)) { throw new TimeoutException("start"); }
                    raise();
                    if (!barrier.SignalAndWait(BarrierTimeout)) { throw new TimeoutException("end"); }
                }
            }
            catch (Exception ex)
            {
                failures.Enqueue(ex);
                barrier.RemoveParticipant();
            }
        }) { IsBackground = true };

        var callbackThread = Worker(() => registrar.RaisePowerBroadcast(PbtApmResumeAutomatic));
        var systemEventsThread = Worker(() => registrar.RaisePowerModeChanged(PowerModes.Resume));
        callbackThread.Start();
        systemEventsThread.Start();

        var wrongCycles = new List<string>();
        for (var i = 0; i < ConcurrentCycles && failures.IsEmpty; i++)
        {
            registrar.RaisePowerModeChanged(PowerModes.Suspend);
            var before = Volatile.Read(ref resumes);
            Assert.True(barrier.SignalAndWait(BarrierTimeout), $"cycle {i}: workers did not start (deadlock?)");
            Assert.True(barrier.SignalAndWait(BarrierTimeout), $"cycle {i}: workers did not finish (deadlock?)");
            var delta = Volatile.Read(ref resumes) - before;
            if (delta != 1 && wrongCycles.Count < 10)
            {
                wrongCycles.Add($"cycle {i}: {delta} resumes");
            }
        }

        Assert.True(callbackThread.Join(BarrierTimeout), "callback thread did not finish");
        Assert.True(systemEventsThread.Join(BarrierTimeout), "SystemEvents thread did not finish");
        Assert.Empty(failures);
        Assert.Empty(wrongCycles);
        Assert.Equal(ConcurrentCycles, Volatile.Read(ref resumes)); // every cycle actually ran
    }

    /// <summary>
    /// <b>Protects:</b> Dispose racing both raw sources neither deadlocks nor throws, and once Dispose
    /// has returned nothing more is raised from the callback.
    /// <b>Catches:</b> Dispose or a raw raise throwing under contention (a torn registration, a timer
    /// disposed twice), a 0x12 still raising Resume after Dispose has returned, and a hang. The fake
    /// here behaves like <c>PowerUnregisterSuspendResumeNotification</c>: unregistering waits for any
    /// callback in flight; every wait has a timeout so a hang becomes a failure.
    /// </summary>
    /// <remarks>
    /// Flake risk: none for a correct implementation. Limit: a regression that unregisters while
    /// holding the dedupe lock (a real deadlock with the native API) is only caught if a callback is
    /// between its disposed check and that lock at the instant Dispose unregisters. That window is a
    /// few instructions wide; in mutation testing this regression was NOT caught. A deterministic test
    /// for it would need a hook inside the production callback, which this suite does not add.
    /// </remarks>
    [Fact]
    public void Dispose_racing_both_sources_does_not_deadlock_or_throw_and_silences_the_callback()
    {
        const int Rounds = 300;
        const int RaisesPerRound = 200;
        var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

        for (var round = 0; round < Rounds && failures.IsEmpty; round++)
        {
            var registrar = new InFlightAwareRegistrar();
            var source = CreateSource(registrar);
            var log = new EventLog(source);
            source.Start();

            using var go = new Barrier(3);
            var raisers = new[]
            {
                new Thread(() => RaiseLoop(go, failures, () => registrar.RaisePowerBroadcast(PbtApmResumeAutomatic), RaisesPerRound)),
                new Thread(() => RaiseLoop(go, failures, () =>
                {
                    registrar.RaisePowerModeChanged(PowerModes.Suspend);
                    registrar.RaisePowerModeChanged(PowerModes.Resume);
                }, RaisesPerRound)),
            };
            foreach (var t in raisers)
            {
                t.IsBackground = true;
                t.Start();
            }

            Assert.True(go.SignalAndWait(BarrierTimeout), $"round {round}: raisers did not start");
            var disposer = new Thread(() =>
            {
                try
                {
                    source.Dispose();
                }
                catch (Exception ex)
                {
                    failures.Enqueue(ex);
                }
            }) { IsBackground = true };
            disposer.Start();

            Assert.True(disposer.Join(BarrierTimeout), $"round {round}: Dispose did not return (deadlock?)");
            var countAtDispose = log.Count;
            foreach (var t in raisers)
            {
                Assert.True(t.Join(BarrierTimeout), $"round {round}: a raiser did not finish (deadlock?)");
            }

            // Dispose has returned and the unregister waited for any callback in flight, so a 0x12
            // delivered now must raise nothing.
            registrar.RaisePowerBroadcast(PbtApmResumeAutomatic);
            Assert.Equal(1, registrar.UnregisterCalls);
            Assert.False(registrar.IsPowerBroadcastRegistered);
            Assert.True(log.Count >= countAtDispose);
            var afterProbe = log.Count;
            registrar.RaisePowerBroadcast(PbtApmResumeAutomatic);
            Assert.Equal(afterProbe, log.Count);
        }

        Assert.Empty(failures);
    }

    private static void RaiseLoop(
        Barrier go, System.Collections.Concurrent.ConcurrentQueue<Exception> failures, Action raise, int count)
    {
        try
        {
            if (!go.SignalAndWait(BarrierTimeout))
            {
                throw new TimeoutException("raiser did not start");
            }

            for (var i = 0; i < count; i++)
            {
                raise();
            }
        }
        catch (Exception ex)
        {
            failures.Enqueue(ex);
        }
    }

    // ------------------------------------------------------------------------------------------
    // Test-local registrars.
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// A registrar that keeps the delegates it was handed after they are removed or unregistered, so
    /// a test can deliver a raise that was already in flight when Dispose ran -- what
    /// <c>SystemEvents</c> does (it raises from a copy of its handler list) and what a native callback
    /// already dispatched does.
    /// </summary>
    private sealed class StaleDeliveryRegistrar : ISystemEventRegistrar
    {
        private PowerModeChangedEventHandler? lastPowerModeHandler;
        private Action<int>? lastPowerBroadcastHandler;

        public void AddPowerModeChanged(PowerModeChangedEventHandler handler) => lastPowerModeHandler = handler;
        public void RemovePowerModeChanged(PowerModeChangedEventHandler handler) { }
        public void AddSessionSwitch(SessionSwitchEventHandler handler) { }
        public void RemoveSessionSwitch(SessionSwitchEventHandler handler) { }
        public void AddSessionEnding(SessionEndingEventHandler handler) { }
        public void RemoveSessionEnding(SessionEndingEventHandler handler) { }
        public void AddNetworkAddressChanged(NetworkAddressChangedEventHandler handler) { }
        public void RemoveNetworkAddressChanged(NetworkAddressChangedEventHandler handler) { }

        public IDisposable? TryRegisterPowerBroadcast(Action<int> onPowerBroadcast, out string? failure)
        {
            lastPowerBroadcastHandler = onPowerBroadcast;
            failure = null;
            return new NoopDisposable();
        }

        public void DeliverStalePowerMode(PowerModes mode) =>
            lastPowerModeHandler?.Invoke(this, new PowerModeChangedEventArgs(mode));

        public void DeliverStalePowerBroadcast(int value) => lastPowerBroadcastHandler?.Invoke(value);

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose() { }
        }
    }

    /// <summary>
    /// A thread-safe registrar whose unregistration waits for any callback in flight, the way
    /// <c>PowerUnregisterSuspendResumeNotification</c> may. Callbacks and unregistration serialise on
    /// one lock, so once unregistration returns no callback is running and none will start.
    /// </summary>
    private sealed class InFlightAwareRegistrar : ISystemEventRegistrar
    {
        private readonly object callbackLock = new();
        private readonly object powerModeLock = new();
        private Action<int>? powerBroadcastHandler;
        private PowerModeChangedEventHandler? powerModeHandler;
        private int unregisterCalls;

        public int UnregisterCalls => Volatile.Read(ref unregisterCalls);

        public bool IsPowerBroadcastRegistered
        {
            get
            {
                lock (callbackLock)
                {
                    return powerBroadcastHandler is not null;
                }
            }
        }

        public void AddPowerModeChanged(PowerModeChangedEventHandler handler)
        {
            lock (powerModeLock)
            {
                powerModeHandler = handler;
            }
        }

        public void RemovePowerModeChanged(PowerModeChangedEventHandler handler)
        {
            lock (powerModeLock)
            {
                if (ReferenceEquals(powerModeHandler, handler))
                {
                    powerModeHandler = null;
                }
            }
        }

        public void AddSessionSwitch(SessionSwitchEventHandler handler) { }
        public void RemoveSessionSwitch(SessionSwitchEventHandler handler) { }
        public void AddSessionEnding(SessionEndingEventHandler handler) { }
        public void RemoveSessionEnding(SessionEndingEventHandler handler) { }
        public void AddNetworkAddressChanged(NetworkAddressChangedEventHandler handler) { }
        public void RemoveNetworkAddressChanged(NetworkAddressChangedEventHandler handler) { }

        public IDisposable? TryRegisterPowerBroadcast(Action<int> onPowerBroadcast, out string? failure)
        {
            lock (callbackLock)
            {
                powerBroadcastHandler = onPowerBroadcast;
            }

            failure = null;
            return new Unregistration(this);
        }

        /// <summary>Delivers a callback; holds the callback lock for its whole duration.</summary>
        public void RaisePowerBroadcast(int value)
        {
            lock (callbackLock)
            {
                powerBroadcastHandler?.Invoke(value);
            }
        }

        /// <summary>Snapshot-then-invoke, as SystemEvents does: a raise racing Remove may still land.</summary>
        public void RaisePowerModeChanged(PowerModes mode)
        {
            PowerModeChangedEventHandler? handler;
            lock (powerModeLock)
            {
                handler = powerModeHandler;
            }

            handler?.Invoke(this, new PowerModeChangedEventArgs(mode));
        }

        private sealed class Unregistration(InFlightAwareRegistrar owner) : IDisposable
        {
            public void Dispose()
            {
                Interlocked.Increment(ref owner.unregisterCalls);
                lock (owner.callbackLock)
                {
                    owner.powerBroadcastHandler = null;
                }
            }
        }
    }
}
