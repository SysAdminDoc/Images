using System.IO;
using System.Windows;
using System.Windows.Controls;
using Images.Services;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class AnnotationEditingTests
{
    [Fact]
    public void HitTest_FindsTheTopmostItem_FollowsAnArrowsCurve_AndMoveShiftsEveryPoint()
    {
        var box = Item(ImageAnnotationKind.Rectangle, 10, 10, width: 100, height: 60);
        var label = Item(ImageAnnotationKind.Text, 40, 30, text: "Hello");
        ImageAnnotationPoint[] curve = [new(200, 200), new(230, 160), new(270, 160), new(300, 200)];
        var arrow = Item(ImageAnnotationKind.Arrow, 200, 200, endX: 300, endY: 200, points: curve);
        List<ImageAnnotationItem> items = [box, label, arrow];

        Assert.Equal(1, ImageAnnotationEditing.HitTest(items, 45, 35, 2));
        Assert.Equal(0, ImageAnnotationEditing.HitTest(items, 60, 9, 2));
        Assert.Equal(2, ImageAnnotationEditing.HitTest(items, 250, 170, 2));
        Assert.Equal(-1, ImageAnnotationEditing.HitTest(items, 250, 199, 2));

        var moved = ImageAnnotationEditing.Move(arrow, 15, -5);
        Assert.Equal((215.0, 195.0, 315.0, 195.0), (moved.X, moved.Y, moved.EndX, moved.EndY));
        Assert.Equal(new ImageAnnotationPoint(245, 155), moved.Points[1]);
    }

    [Fact]
    public void Window_SelectsAPlacedItem_MovesAndRestylesIt_DeletesIt_AndUndoStepsBack()
    {
        WindowThread.Run(() =>
        {
            using var temp = TestDirectory.Create();
            var path = Path.Combine(temp.Path, "photo.png");
            using (var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Teal, 400, 300))
                image.Write(path);
            ImageAnnotationPlan? applied = null;
            var window = new AnnotationsWindow(path, plan => applied = plan);
            try
            {
                WindowThread.Arrange(window);
                var canvas = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("PreviewCanvas"));
                Point At(double x, double y) => new(canvas.ActualWidth * x, canvas.ActualHeight * y);

                window.SelectTool(ImageAnnotationKind.Rectangle);
                Assert.True(window.PressAt(At(0.30, 0.30)));
                window.MoveTo(At(0.45, 0.45));
                window.ReleaseAt(At(0.45, 0.45));
                window.SelectTool(ImageAnnotationKind.Text);
                Assert.False(window.PressAt(At(0.75, 0.75)));
                Assert.Equal(2, window.ItemCount);
                var list = Assert.IsType<ListBox>(window.FindName("ItemList"));
                Assert.Equal(2, list.Items.Count);

                // A press on the box selects it instead of placing text, and dragging moves it.
                var before = window.Item(0);
                Assert.True(window.PressAt(At(0.31, 0.31)));
                Assert.Equal(0, window.SelectedIndex);
                Assert.Equal(0, list.SelectedIndex);
                window.MoveTo(At(0.41, 0.36));
                window.ReleaseAt(At(0.41, 0.36));
                Assert.Equal(2, window.ItemCount);
                var scale = Math.Min(canvas.ActualWidth / 400, canvas.ActualHeight / 300);
                var (dx, dy) = (canvas.ActualWidth * 0.10 / scale, canvas.ActualHeight * 0.05 / scale);
                var after = window.Item(0);
                Assert.Equal(before.X + dx, after.X, 3);
                Assert.Equal(before.Y + dy, after.Y, 3);

                window.PickColor("#89B4FA");
                Assert.Equal("#89B4FA", window.Item(0).Color);
                Assert.NotEqual("#89B4FA", window.Item(1).Color);

                list.SelectedIndex = 1;
                Assert.Equal(1, window.SelectedIndex);
                Assert.IsType<TextBox>(window.FindName("AnnotationTextBox")).Text = "Fixed typo";
                Assert.Equal("Fixed typo", window.Item(1).Text);

                window.DeleteSelected();
                Assert.Equal(1, window.ItemCount);
                Assert.Equal(-1, window.SelectedIndex);

                window.Undo();
                Assert.Equal("Fixed typo", window.Item(1).Text);
                window.Undo();
                window.Undo();
                Assert.Equal(before.X + dx, window.Item(0).X, 3);
                Assert.Equal("#F38BA8", window.Item(0).Color);
                window.Undo();
                Assert.Equal(before.X, window.Item(0).X, 3);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static ImageAnnotationItem Item(
        ImageAnnotationKind kind, double x, double y, double width = 0, double height = 0,
        double endX = 0, double endY = 0, string text = "", IReadOnlyList<ImageAnnotationPoint>? points = null)
        => new(kind, x, y, width, height, endX, endY, text, 1, "#F38BA8", 4, 34, points ?? []);
}
