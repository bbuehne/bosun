using Bosun.Tests.UI.Fakes;
using Bosun.UI;

namespace Bosun.Tests.UI;

/// <summary>
/// bs-gc9t: the virtual screen is only the bounding box of the monitors, so a window can be inside it and still be
/// on no monitor. These tests use monitor layouts as plain numbers (device-independent units); no real display.
/// </summary>
public sealed class WindowPlacementOnMonitorsTests
{
    // A wide 1920x1080 monitor, and a smaller 1280x720 one to its right whose top is lower: the bounding box is
    // 0..3200 x 0..1220 and the area above the small monitor (x 1920..3200, y 0..500) is shown by nothing.
    private static readonly ScreenBounds Primary = new(0, 0, 1920, 1080);
    private static readonly ScreenBounds Small = new(1920, 500, 1280, 720);
    private static readonly ScreenBounds UnevenBox = new(0, 0, 3200, 1220);

    private static WindowPlacement At(double left, double top, double width = 800, double height = 600) =>
        new() { Left = left, Top = top, Width = width, Height = height, IsMaximized = false };

    private static bool InsideMonitor(WindowPlacement p, ScreenBounds m) =>
        p.Left >= m.Left && p.Top >= m.Top && p.Left + p.Width <= m.Right && p.Top + p.Height <= m.Bottom;

    [Fact]
    public void A_window_in_the_gap_of_the_bounding_box_is_moved_onto_the_nearest_monitor()
    {
        var clamped = WindowPlacementClamper.Clamp(At(2400, 20), UnevenBox, [Primary, Small]);

        Assert.True(InsideMonitor(clamped, Small), $"{clamped}");
    }

    [Fact]
    public void The_same_window_is_left_alone_when_the_bounding_box_alone_is_known()
    {
        // The reported defect: with no monitor data a window in the gap counts as on screen.
        var placement = At(2400, 20);

        Assert.Equal(placement, WindowPlacementClamper.Clamp(placement, UnevenBox, []));
        Assert.Equal(placement, WindowPlacementClamper.Clamp(placement, UnevenBox));
    }

    [Fact]
    public void A_window_fully_on_a_monitor_is_not_moved()
    {
        var placement = At(2000, 550, 600, 400);

        Assert.Equal(placement, WindowPlacementClamper.Clamp(placement, UnevenBox, [Primary, Small]));
    }

    [Fact]
    public void A_window_sufficiently_visible_on_a_monitor_is_not_moved_even_though_part_of_it_hangs_off()
    {
        // 300 wide of an 800 wide window is on the primary monitor and its whole title band is.
        var placement = At(1620, 100);

        var clamped = WindowPlacementClamper.Clamp(placement, UnevenBox, [Primary, Small]);

        Assert.Equal(placement, clamped);
    }

    [Fact]
    public void A_window_that_straddles_two_monitors_is_not_moved()
    {
        var placement = At(1500, 520, 900, 500);

        Assert.Equal(placement, WindowPlacementClamper.Clamp(placement, UnevenBox, [Primary, Small]));
    }

    [Fact]
    public void A_window_with_only_a_sliver_showing_is_moved()
    {
        // 40 units of width on the primary monitor: not enough to grab the title bar.
        var clamped = WindowPlacementClamper.Clamp(At(1880, 100), UnevenBox, [Primary, Small]);

        Assert.True(InsideMonitor(clamped, Primary) || InsideMonitor(clamped, Small), $"{clamped}");
    }

    [Fact]
    public void A_window_whose_title_band_is_above_the_top_of_every_monitor_is_moved()
    {
        // Only its lower part shows; the title bar that would drag it does not.
        var clamped = WindowPlacementClamper.Clamp(At(200, -400), UnevenBox, [Primary, Small]);

        Assert.True(clamped.Top >= 0, $"{clamped}");
        Assert.True(InsideMonitor(clamped, Primary));
    }

    [Fact]
    public void A_window_on_a_monitor_that_was_unplugged_lands_on_the_remaining_one()
    {
        var clamped = WindowPlacementClamper.Clamp(At(2300, 600), Primary, [Primary]);

        Assert.True(InsideMonitor(clamped, Primary), $"{clamped}");
    }

    [Fact]
    public void A_window_that_was_on_the_primary_lands_on_the_monitor_nearest_to_it_not_on_the_primary()
    {
        // Two monitors remain, the saved spot is far to the right of both: the right one is nearer.
        var left = new ScreenBounds(0, 0, 1920, 1080);
        var right = new ScreenBounds(1920, 0, 1920, 1080);

        var clamped = WindowPlacementClamper.Clamp(At(6000, 100), new ScreenBounds(0, 0, 3840, 1080), [left, right]);

        Assert.True(InsideMonitor(clamped, right), $"{clamped}");
    }

    [Fact]
    public void Monitors_at_negative_coordinates_are_handled()
    {
        var leftOfPrimary = new ScreenBounds(-1920, -200, 1920, 1080);
        var box = new ScreenBounds(-1920, -200, 3840, 1280);

        var onIt = At(-1500, 0);
        Assert.Equal(onIt, WindowPlacementClamper.Clamp(onIt, box, [Primary, leftOfPrimary]));

        // Above the left monitor, in the part of the box the monitors do not cover.
        var clamped = WindowPlacementClamper.Clamp(At(-1500, -700), box, [Primary, leftOfPrimary]);
        Assert.True(InsideMonitor(clamped, leftOfPrimary), $"{clamped}");
        Assert.True(clamped.Left < 0);
    }

    [Fact]
    public void A_removed_monitor_at_negative_coordinates_sends_the_window_back_to_the_primary()
    {
        var clamped = WindowPlacementClamper.Clamp(At(-1500, 100), Primary, [Primary]);

        Assert.True(InsideMonitor(clamped, Primary), $"{clamped}");
    }

    [Fact]
    public void A_window_larger_than_the_monitor_it_is_moved_to_is_shrunk_to_fit_it()
    {
        var clamped = WindowPlacementClamper.Clamp(At(2300, 0, 3000, 2000), UnevenBox, [Primary, Small]);

        Assert.True(clamped.Width <= UnevenBox.Width);
        Assert.True(InsideMonitor(clamped, Small) || InsideMonitor(clamped, Primary), $"{clamped}");
    }

    [Fact]
    public void An_unusable_position_goes_to_the_primary_monitor()
    {
        var clamped = WindowPlacementClamper.Clamp(At(double.NaN, double.NaN), UnevenBox, [Primary, Small]);

        Assert.Equal(Primary.Left, clamped.Left);
        Assert.Equal(Primary.Top, clamped.Top);
    }

    [Fact]
    public void The_maximized_flag_survives_a_move()
    {
        var placement = At(2400, 20) with { IsMaximized = true };

        Assert.True(WindowPlacementClamper.Clamp(placement, UnevenBox, [Primary, Small]).IsMaximized);
    }

    [Fact]
    public void The_default_placement_is_centred_on_the_primary_monitor_not_on_the_bounding_box()
    {
        var placement = WindowPlacementClamper.CreateDefault(UnevenBox, [Primary, Small]);

        Assert.True(InsideMonitor(placement, Primary), $"{placement}");
        Assert.Equal((Primary.Width - placement.Width) / 2, placement.Left);
    }

    [Fact]
    public void Without_monitors_the_default_is_centred_on_the_virtual_screen_as_before()
    {
        Assert.Equal(WindowPlacementClamper.CreateDefault(UnevenBox), WindowPlacementClamper.CreateDefault(UnevenBox, []));
    }

    // ------------------------------------------------------------------------------------------
    // The controller applies it, and survives a layout that cannot be read
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void The_controller_moves_a_saved_placement_that_is_on_no_monitor()
    {
        var window = new FakeAppWindow();
        var controller = new MainWindowController(
            window,
            new FakeWindowPlacementStore(At(2400, 20)),
            new FakeVirtualScreenProvider(UnevenBox, [Primary, Small]));

        controller.Initialize(Bosun.UI.LaunchContext.Autostart, Bosun.Hosting.ConfigReadinessState.Loaded);

        Assert.True(InsideMonitor(window.GetPlacement(), Small));
    }

    [Fact]
    public void The_controller_falls_back_to_the_bounding_box_when_the_monitors_cannot_be_read()
    {
        var window = new FakeAppWindow();
        var provider = new FakeVirtualScreenProvider(UnevenBox, [Primary, Small]) { MonitorsThrow = new InvalidOperationException("no") };
        var saved = At(2400, 20);
        var controller = new MainWindowController(window, new FakeWindowPlacementStore(saved), provider);

        controller.Initialize(Bosun.UI.LaunchContext.Autostart, Bosun.Hosting.ConfigReadinessState.Loaded);

        Assert.Equal(saved, window.GetPlacement());
    }
}

/// <summary>bs-gc9t: monitor rectangles arrive in pixels and the window geometry is in WPF's device-independent
/// units; the conversion must hold at any DPI and with the layout starting at a negative origin.</summary>
public sealed class MonitorGeometryTests
{
    private static MonitorPixels Monitor(int l, int t, int r, int b, bool primary = false, int inset = 0) =>
        new(new PixelRect(l, t, r, b), new PixelRect(l, t, r, b - inset), primary);

    [Fact]
    public void At_100_percent_the_pixels_are_the_units()
    {
        var result = MonitorGeometry.WorkAreasInDeviceIndependentUnits(
            [Monitor(0, 0, 1920, 1080, primary: true, inset: 40), Monitor(1920, 500, 3200, 1220)],
            new ScreenBounds(0, 0, 3200, 1220));

        Assert.Equal(new ScreenBounds(0, 0, 1920, 1040), result[0]);
        Assert.Equal(new ScreenBounds(1920, 500, 1280, 720), result[1]);
    }

    [Fact]
    public void At_150_percent_the_units_are_the_pixels_divided_by_the_scale()
    {
        // 3840x2160 pixels is 2560x1440 units at 150%, the way WPF reports the virtual screen.
        var result = MonitorGeometry.WorkAreasInDeviceIndependentUnits(
            [Monitor(0, 0, 3840, 2160, primary: true)],
            new ScreenBounds(0, 0, 2560, 1440));

        Assert.Equal(new ScreenBounds(0, 0, 2560, 1440), Assert.Single(result));
    }

    [Fact]
    public void A_layout_that_starts_at_a_negative_origin_is_anchored_on_the_virtual_screens_own_origin()
    {
        // A second monitor left of the primary: pixels -2880..0 and 0..3840 at 150%.
        var result = MonitorGeometry.WorkAreasInDeviceIndependentUnits(
            [Monitor(0, 0, 3840, 2160, primary: true), Monitor(-2880, 0, 0, 1620)],
            new ScreenBounds(-1920, 0, 4480, 1440));

        Assert.Equal(new ScreenBounds(0, 0, 2560, 1440), result[0]);
        Assert.Equal(new ScreenBounds(-1920, 0, 1920, 1080), result[1]);
    }

    [Fact]
    public void The_primary_monitor_comes_first_whatever_the_enumeration_order()
    {
        var result = MonitorGeometry.WorkAreasInDeviceIndependentUnits(
            [Monitor(1920, 0, 3840, 1080), Monitor(0, 0, 1920, 1080, primary: true)],
            new ScreenBounds(0, 0, 3840, 1080));

        Assert.Equal(0, result[0].Left);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-5, 100)]
    [InlineData(100, double.NaN)]
    public void An_unusable_virtual_screen_gives_no_monitors_so_the_caller_falls_back(double width, double height)
    {
        Assert.Empty(MonitorGeometry.WorkAreasInDeviceIndependentUnits(
            [Monitor(0, 0, 1920, 1080, primary: true)], new ScreenBounds(0, 0, width, height)));
    }

    [Fact]
    public void No_monitors_gives_none()
    {
        Assert.Empty(MonitorGeometry.WorkAreasInDeviceIndependentUnits([], new ScreenBounds(0, 0, 1920, 1080)));
    }
}
