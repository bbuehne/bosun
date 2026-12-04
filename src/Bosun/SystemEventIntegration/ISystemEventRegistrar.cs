using Microsoft.Win32;
using System.Net.NetworkInformation;

namespace Bosun.SystemEventIntegration;

/// <summary>
/// Seam around the raw <c>+=</c>/<c>-=</c> calls to the three static event sources
/// <see cref="Win32SystemEventSource"/> wraps. Exists purely so the "subscribe once on
/// <see cref="ISystemEventSource.Start"/>, unsubscribe exactly once on <see cref="IDisposable.Dispose"/>"
/// discipline -- and the filtering/coalescing logic layered on top of it -- can be unit tested with
/// a spy in the default suite, without any test touching the real static
/// <c>Microsoft.Win32.SystemEvents</c>/<c>NetworkChange</c> classes (which fire on the OS's own
/// schedule; see <see cref="ISystemEventSource"/>'s remarks).
/// </summary>
/// <remarks>
/// This is an internal implementation detail of <see cref="Win32SystemEventSource"/>, not a second
/// public seam alongside <see cref="ISystemEventSource"/> -- the brief for bs-0wz asks for "one
/// interface, one Win32 implementation, one fake", and that is still exactly what callers of this
/// namespace see. <see cref="RealSystemEventRegistrar"/> is deliberately as thin as possible (pure
/// passthrough, no logic) so it needs no unit test of its own beyond compiling; everything with
/// actual behaviour (filtering <c>PowerModes.StatusChange</c>, filtering non-lock
/// <c>SessionSwitchReason</c> values, debouncing network-change bursts, and the
/// subscribe/unsubscribe bookkeeping itself) lives in <see cref="Win32SystemEventSource"/> and is
/// exercised through this seam instead.
/// </remarks>
internal interface ISystemEventRegistrar
{
    void AddPowerModeChanged(PowerModeChangedEventHandler handler);
    void RemovePowerModeChanged(PowerModeChangedEventHandler handler);
    void AddSessionSwitch(SessionSwitchEventHandler handler);
    void RemoveSessionSwitch(SessionSwitchEventHandler handler);

    /// <summary>
    /// <c>SystemEvents.SessionEnding</c> (logoff / shutdown in progress). Added for ADR-021
    /// Decision 5, whose Claude Code session classifier freezes while Windows ends the session.
    /// Nothing subscribes yet (bs-vqh.7 adds only the seam).
    /// </summary>
    void AddSessionEnding(SessionEndingEventHandler handler);
    void RemoveSessionEnding(SessionEndingEventHandler handler);
    void AddNetworkAddressChanged(NetworkAddressChangedEventHandler handler);
    void RemoveNetworkAddressChanged(NetworkAddressChangedEventHandler handler);

    /// <summary>
    /// Registers for raw suspend/resume broadcasts from <c>PowerRegisterSuspendResumeNotification</c>
    /// (ADR-026, bs-4gv) and calls <paramref name="onPowerBroadcast"/> with the <c>PBT_*</c> value
    /// (<c>PBT_APMSUSPEND</c> 0x4, <c>PBT_APMRESUMESUSPEND</c> 0x7, <c>PBT_APMRESUMEAUTOMATIC</c> 0x12).
    /// The callback runs on a system thread. Returns the registration to dispose, or <see langword="null"/>
    /// with <paramref name="failure"/> set when Windows refuses; it never throws, because failing to
    /// register must leave Bosun running on <c>SystemEvents</c> alone.
    /// </summary>
    IDisposable? TryRegisterPowerBroadcast(Action<int> onPowerBroadcast, out string? failure);
}

/// <summary>Production <see cref="ISystemEventRegistrar"/>: a pure passthrough to the real static
/// event sources. Constructing this does nothing observable by itself -- no subscription happens
/// until one of the <c>Add*</c> methods is actually called, matching every other worktree-safety
/// rule in this codebase (CLAUDE.md).</summary>
internal sealed class RealSystemEventRegistrar : ISystemEventRegistrar
{
    public void AddPowerModeChanged(PowerModeChangedEventHandler handler) => SystemEvents.PowerModeChanged += handler;

    public void RemovePowerModeChanged(PowerModeChangedEventHandler handler) => SystemEvents.PowerModeChanged -= handler;

    public void AddSessionSwitch(SessionSwitchEventHandler handler) => SystemEvents.SessionSwitch += handler;

    public void RemoveSessionSwitch(SessionSwitchEventHandler handler) => SystemEvents.SessionSwitch -= handler;

    public void AddSessionEnding(SessionEndingEventHandler handler) => SystemEvents.SessionEnding += handler;

    public void RemoveSessionEnding(SessionEndingEventHandler handler) => SystemEvents.SessionEnding -= handler;

    public void AddNetworkAddressChanged(NetworkAddressChangedEventHandler handler) => NetworkChange.NetworkAddressChanged += handler;

    public void RemoveNetworkAddressChanged(NetworkAddressChangedEventHandler handler) => NetworkChange.NetworkAddressChanged -= handler;

    public IDisposable? TryRegisterPowerBroadcast(Action<int> onPowerBroadcast, out string? failure) =>
        Interop.PowerSuspendResumeRegistration.TryRegister(onPowerBroadcast, out failure);
}
