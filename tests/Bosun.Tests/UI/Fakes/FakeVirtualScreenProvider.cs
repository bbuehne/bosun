using Bosun.UI;

namespace Bosun.Tests.UI.Fakes;

internal sealed class FakeVirtualScreenProvider : IVirtualScreenProvider
{
    private readonly ScreenBounds _bounds;
    private readonly IReadOnlyList<ScreenBounds> _monitors;

    /// <param name="monitors">The monitors' work areas; none by default, which is a layout that could not be read.</param>
    public FakeVirtualScreenProvider(ScreenBounds bounds, IReadOnlyList<ScreenBounds>? monitors = null)
    {
        _bounds = bounds;
        _monitors = monitors ?? [];
    }

    /// <summary>When set, <see cref="GetMonitorWorkAreas"/> throws it.</summary>
    public Exception? MonitorsThrow { get; set; }

    public ScreenBounds GetVirtualScreenBounds() => _bounds;

    public IReadOnlyList<ScreenBounds> GetMonitorWorkAreas() => MonitorsThrow is { } ex ? throw ex : _monitors;
}
