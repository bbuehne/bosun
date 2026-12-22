using System.Runtime.InteropServices;

namespace Bosun.UI;

/// <summary>A rectangle in device pixels, as Win32 reports it (right and bottom are exclusive).</summary>
public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

/// <summary>One attached monitor: its full rectangle, its work area (without the taskbar), and whether it is
/// the primary one.</summary>
public readonly record struct MonitorPixels(PixelRect Bounds, PixelRect WorkArea, bool IsPrimary);

/// <summary>
/// The monitors attached right now, read with <c>EnumDisplayMonitors</c> and <c>GetMonitorInfo</c> (bs-gc9t).
/// This is the whole of the monitor interop; everything that decides anything from it is in
/// <see cref="MonitorGeometry"/> and <see cref="WindowPlacementClamper"/>, which are tested against plain
/// numbers. WPF has no per-monitor API of its own, only the bounding box of all of them.
/// </summary>
internal static class Win32MonitorEnumerator
{
    private const uint MonitorInfoPrimary = 1;

    /// <summary>The attached monitors, or an empty list when they cannot be read.</summary>
    public static IReadOnlyList<MonitorPixels> Enumerate()
    {
        var monitors = new List<MonitorPixels>();

        bool OnMonitor(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                monitors.Add(new MonitorPixels(
                    new PixelRect(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right, info.Monitor.Bottom),
                    new PixelRect(info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom),
                    (info.Flags & MonitorInfoPrimary) != 0));
            }

            return true;
        }

        // The delegate is a local that outlives the synchronous call, so it cannot be collected under it.
        var callback = new MonitorEnumProc(OnMonitor);
        return EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero) ? monitors : [];
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}

/// <summary>
/// Turns monitor rectangles in pixels into the device-independent units WPF's <c>Window.Left</c> and
/// <c>SystemParameters.VirtualScreen*</c> use. No scale is assumed: the factor is the ratio of the pixel
/// bounding box of all the monitors to WPF's own virtual-screen size, which are the same screen measured in two
/// units, so it holds whatever the DPI settings and DPI awareness are.
/// </summary>
public static class MonitorGeometry
{
    /// <summary>The monitors' work areas in WPF units, the primary monitor first. Empty if <paramref name="monitors"/>
    /// is empty or the virtual screen has no size (nothing trustworthy to convert with).</summary>
    public static IReadOnlyList<ScreenBounds> WorkAreasInDeviceIndependentUnits(
        IReadOnlyList<MonitorPixels> monitors,
        ScreenBounds virtualScreen)
    {
        ArgumentNullException.ThrowIfNull(monitors);

        if (monitors.Count == 0 || !(virtualScreen.Width > 0) || !(virtualScreen.Height > 0))
        {
            return [];
        }

        var left = monitors.Min(m => m.Bounds.Left);
        var top = monitors.Min(m => m.Bounds.Top);
        var pixelsWide = monitors.Max(m => m.Bounds.Right) - left;
        var pixelsHigh = monitors.Max(m => m.Bounds.Bottom) - top;
        if (pixelsWide <= 0 || pixelsHigh <= 0)
        {
            return [];
        }

        var scaleX = pixelsWide / virtualScreen.Width;
        var scaleY = pixelsHigh / virtualScreen.Height;

        ScreenBounds Convert(PixelRect r) => new(
            virtualScreen.Left + (r.Left - left) / scaleX,
            virtualScreen.Top + (r.Top - top) / scaleY,
            r.Width / scaleX,
            r.Height / scaleY);

        return monitors
            .OrderByDescending(m => m.IsPrimary)
            .Select(m => Convert(m.WorkArea))
            .Where(b => b.Width > 0 && b.Height > 0)
            .ToList();
    }
}
