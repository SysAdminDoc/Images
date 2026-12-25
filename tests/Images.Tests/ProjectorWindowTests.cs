using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Images.Services;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class ProjectorWindowTests
{
    [Fact]
    public void OtherMonitors_LeavesOutTheMainWindowsOwnDisplay()
    {
        var first = new MonitorService.MonitorInfo { DeviceName = @"\\.\DISPLAY1", DisplayNumber = 1 };
        var second = new MonitorService.MonitorInfo { DeviceName = @"\\.\DISPLAY2", DisplayNumber = 2 };

        Assert.Equal([second], ProjectorWindow.OtherMonitors([first, second], @"\\.\display1"));
        Assert.Empty(ProjectorWindow.OtherMonitors([first], @"\\.\DISPLAY1"));
    }

    [Fact]
    public void Projector_ShowsOnlyThePicture_FollowsTheViewModel_AndKeepsTheScreenAwakeUntilClosed()
    {
        WindowThread.Run(() =>
        {
            var monitor = new MonitorService.MonitorInfo
            {
                DeviceName = @"\\.\DISPLAY9",
                DisplayNumber = 9,
                BoundsPhysical = new Rect(0, 0, 800, 600),
            };
            var source = new Source { CurrentImage = Picture(Colors.Teal) };
            var window = new ProjectorWindow(monitor, source);
            try
            {
                window.Show();
                window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);

                Assert.Equal(WindowStyle.None, window.WindowStyle);
                Assert.False(window.ShowActivated);
                Assert.False(window.ShowInTaskbar);
                Assert.Same(source.CurrentImage, window.Image.Source);
                Assert.False(window.Image.IsHitTestVisible);
                Assert.True(window.KeepsDisplayAwake);

                window.ApplyView(new SyncedView(2, 0.1, -0.1));
                Assert.Equal(2, window.Image.GetSyncedView()!.Value.Scale, 3);
            }
            finally
            {
                window.Close();
            }

            Assert.False(window.KeepsDisplayAwake);
        });
    }

    private static BitmapSource Picture(Color color)
    {
        var pixels = new byte[64 * 48 * 4];
        for (var i = 0; i < pixels.Length; i += 4)
            (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (color.B, color.G, color.R, 255);
        var bitmap = BitmapSource.Create(64, 48, 96, 96, PixelFormats.Bgra32, null, pixels, 64 * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private sealed class Source
    {
        public BitmapSource? CurrentImage { get; init; }
    }
}
