using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Bosun.SystemEventIntegration.Interop;

/// <summary>
/// Registers a callback with <c>PowerRegisterSuspendResumeNotification</c> (powrprof.dll) so Bosun
/// hears <c>PBT_APMRESUMEAUTOMATIC</c> (0x12), the one resume notification
/// <c>Microsoft.Win32.SystemEvents.PowerModeChanged</c> never raises (ADR-026, bs-4gv). Reached only
/// through <see cref="ISystemEventRegistrar.TryRegisterPowerBroadcast"/>; nothing else may call it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Third interop file, deliberately.</b> docs/ARCHITECTURE.md §3 keeps raw interop behind
/// <c>ISessionMonitor</c> (<c>NativeTcpTable.cs</c>, <c>NativeProcessInfo.cs</c>), with
/// <c>Win32ProcessJob</c> as an earlier sanctioned exception. The maintainer's bs-4gv decision
/// (2026-12-03, option A) calls for exactly this P/Invoke behind the existing registrar seam, and
/// there is no managed API for it. It stays in this one file and is not used for anything else.
/// </para>
/// <para>
/// <b>Signatures</b> (Microsoft Learn, <c>powerbase.h</c> / <c>powrprof.h</c>; the constant's value is
/// from the Windows SDK header <c>powrprof.h</c>, which Learn does not print):
/// </para>
/// <code>
/// DWORD PowerRegisterSuspendResumeNotification(DWORD Flags, HANDLE Recipient, PHPOWERNOTIFY RegistrationHandle);
/// DWORD PowerUnregisterSuspendResumeNotification(HPOWERNOTIFY RegistrationHandle);
/// ULONG DeviceNotifyCallbackRoutine(PVOID Context, ULONG Type, PVOID Setting);
/// typedef struct { PDEVICE_NOTIFY_CALLBACK_ROUTINE Callback; PVOID Context; } DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS;
/// #define DEVICE_NOTIFY_CALLBACK 2
/// </code>
/// <para>
/// <b>Lifetime.</b> The callback is a managed delegate turned into a native function pointer, so the
/// delegate is held in a field for the whole registration: a collected delegate would leave Windows
/// calling freed memory. The subscribe-parameters block is native memory kept for the same span. If
/// unregistering fails, both are deliberately leaked rather than freed, because a late callback into
/// freed memory is worse than a few bytes.
/// </para>
/// <para>
/// <b>Threading.</b> The callback runs on a system thread, not the <c>SystemEvents</c> thread. It must
/// return promptly and must never let an exception cross the native boundary (that would terminate the
/// process), so every managed failure is swallowed here and success is returned to Windows. The
/// handler passed in is expected to only record state and raise an event.
/// <see cref="Dispose"/> must not be called from inside the callback:
/// <c>PowerUnregisterSuspendResumeNotification</c> may wait for a callback in flight.
/// </para>
/// </remarks>
internal sealed class PowerSuspendResumeRegistration : IDisposable
{
    private const uint DeviceNotifyCallback = 2; // DEVICE_NOTIFY_CALLBACK, powrprof.h
    private const uint ErrorSuccess = 0;

    private readonly DeviceNotifyCallbackRoutine callback;
    private readonly Action<int> onPowerBroadcast;
    private readonly object gate = new();
    private IntPtr parameters;
    private IntPtr registration;
    private bool disposed;

    private PowerSuspendResumeRegistration(Action<int> onPowerBroadcast)
    {
        this.onPowerBroadcast = onPowerBroadcast;
        callback = OnCallback;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceNotifySubscribeParameters
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerRegisterSuspendResumeNotification(uint flags, IntPtr recipient, out IntPtr registrationHandle);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);

    /// <summary>Registers; returns null with <paramref name="failure"/> set if Windows refuses or the
    /// entry point is missing. Never throws.</summary>
    public static PowerSuspendResumeRegistration? TryRegister(Action<int> onPowerBroadcast, out string? failure)
    {
        var result = new PowerSuspendResumeRegistration(onPowerBroadcast);
        try
        {
            result.parameters = Marshal.AllocHGlobal(Marshal.SizeOf<DeviceNotifySubscribeParameters>());
            Marshal.StructureToPtr(
                new DeviceNotifySubscribeParameters
                {
                    Callback = Marshal.GetFunctionPointerForDelegate(result.callback),
                    Context = IntPtr.Zero,
                },
                result.parameters,
                fDeleteOld: false);

            var error = PowerRegisterSuspendResumeNotification(DeviceNotifyCallback, result.parameters, out var handle);
            if (error != ErrorSuccess)
            {
                // Nothing was registered, so nothing can call back: safe to free.
                result.ReleaseParameters();
                result.disposed = true;
                failure = "PowerRegisterSuspendResumeNotification returned error "
                    + error.ToString(CultureInfo.InvariantCulture)
                    + ": " + new Win32Exception(unchecked((int)error)).Message;
                return null;
            }

            result.registration = handle;
            failure = null;
            return result;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ArgumentException or OutOfMemoryException)
        {
            // Registration never happened (or the call does not exist on this system), so nothing can call back.
            result.ReleaseParameters();
            result.disposed = true;
            failure = ex.GetType().Name + ": " + ex.Message;
            return null;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;

            if (PowerUnregisterSuspendResumeNotification(registration) == ErrorSuccess)
            {
                registration = IntPtr.Zero;
                ReleaseParameters();
            }

            // On failure the memory and the delegate stay alive (see the class remarks).
            GC.KeepAlive(callback);
        }
    }

    private void ReleaseParameters()
    {
        if (parameters != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(parameters);
            parameters = IntPtr.Zero;
        }
    }

    private uint OnCallback(IntPtr context, uint type, IntPtr setting)
    {
        try
        {
            onPowerBroadcast(unchecked((int)type));
        }
        catch (Exception)
        {
            // Must not cross the native boundary; the handler owns its own logging.
        }

        return ErrorSuccess;
    }
}
