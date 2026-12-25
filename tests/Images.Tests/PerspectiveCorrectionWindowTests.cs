using System.IO;
using System.Windows;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class PerspectiveCorrectionWindowTests
{
    [Fact]
    public void Corners_CanBeMovedWithTwoClicksInsteadOfADrag()
    {
        WindowThread.Run(() =>
        {
            using var temp = TestDirectory.Create();
            var path = Path.Combine(temp.Path, "photo.png");
            using (var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Teal, 400, 300))
                image.Write(path);
            var window = new PerspectiveCorrectionWindow(path, _ => { });
            try
            {
                WindowThread.Arrange(window);
                var canvas = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("PreviewCanvas"));

                var corner = window.CornerOnCanvas(0);
                Assert.True(window.PressAt(corner));
                window.ReleaseAt();
                Assert.Equal(0, window.PickedCorner);

                Assert.True(window.PressAt(new Point(canvas.ActualWidth / 2, canvas.ActualHeight / 2)));
                window.ReleaseAt();

                Assert.Null(window.PickedCorner);
                Assert.InRange(window.Corners[0].X, 150, 250);
                Assert.InRange(window.Corners[0].Y, 100, 200);
            }
            finally
            {
                window.Close();
            }
        });
    }
}
