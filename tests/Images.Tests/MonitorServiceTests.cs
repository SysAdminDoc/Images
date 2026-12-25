using Images.Services;

namespace Images.Tests;

public sealed class MonitorServiceTests
{
    [Fact]
    public void GetAllMonitors_ReturnsNonNullList()
    {
        var monitors = MonitorService.GetAllMonitors();

        Assert.NotNull(monitors);
    }

    [Fact]
    public void GetAllMonitors_ReturnsAtLeastOneMonitor()
    {
        var monitors = MonitorService.GetAllMonitors();

        Assert.NotEmpty(monitors);
    }

    [Fact]
    public void GetAllMonitors_EachMonitorHasDeviceName()
    {
        var monitors = MonitorService.GetAllMonitors();

        foreach (var monitor in monitors)
        {
            Assert.False(string.IsNullOrEmpty(monitor.DeviceName));
        }
    }

    [Fact]
    public void SanitizeDeviceName_RemovesPrefix()
    {
        var sanitized = MonitorService.SanitizeDeviceName(@"\\.\DISPLAY1");

        Assert.Equal("DISPLAY1", sanitized);
    }

    [Fact]
    public void AWindowClosedOnTheSecondMonitor_IsPlacedThereAgain_AndOnTheMainOneWhenThatMonitorIsGone()
    {
        var main = new System.Windows.Rect(0, 0, 1920, 1040);
        var second = new System.Windows.Rect(1920, 0, 2560, 1400);
        var both = new[] { main, second };

        // Mostly on the second monitor, overlapping the main one by 100 px.
        Assert.Equal(second, MonitorService.PickWorkArea(1820, 100, 1200, 800, both, main));
        var fitted = MonitorService.FitInside(1820, 100, 1200, 800, second, 640, 400, 24);
        Assert.Equal((1920.0, 100.0, 1200.0, 800.0), fitted);

        // The second monitor unplugged: the main one, shrunk and moved fully inside.
        var gone = MonitorService.PickWorkArea(2500, 300, 2400, 1300, [main], main);
        Assert.Equal(main, gone);
        var (left, top, width, height) = MonitorService.FitInside(2500, 300, 2400, 1300, gone, 640, 400, 24);
        Assert.Equal((1896.0, 1016.0), (width, height));
        Assert.True(left >= main.Left && left + width <= main.Right);
        Assert.True(top >= main.Top && top + height <= main.Bottom);

        // No saved position yet.
        Assert.Equal(main, MonitorService.PickWorkArea(double.NaN, double.NaN, 1200, 800, both, main));
        Assert.True(double.IsNaN(MonitorService.FitInside(double.NaN, double.NaN, 1200, 800, main, 640, 400, 24).Left));
    }
}
