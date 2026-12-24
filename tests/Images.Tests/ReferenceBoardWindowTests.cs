using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class ReferenceBoardWindowTests
{
    [Fact]
    public void DragMouseUp_HandlesOnlyActiveDragHandle()
    {
        RunOnSta(() =>
        {
            var element = new Border();
            var activeHandle = new Border();
            var otherHandle = new Border();

            Assert.True(ReferenceBoardWindow.ShouldHandleDragMouseUp(element, activeHandle, activeHandle));
            Assert.False(ReferenceBoardWindow.ShouldHandleDragMouseUp(null, activeHandle, activeHandle));
            Assert.False(ReferenceBoardWindow.ShouldHandleDragMouseUp(element, null, activeHandle));
            Assert.False(ReferenceBoardWindow.ShouldHandleDragMouseUp(element, activeHandle, otherHandle));
        });
    }

    [Fact]
    public void LostMouseCapture_ClearsOnlyActiveDragHandle()
    {
        RunOnSta(() =>
        {
            var activeHandle = new Border();
            var otherHandle = new Border();

            Assert.True(ReferenceBoardWindow.ShouldClearDragForLostCapture(activeHandle, activeHandle));
            Assert.False(ReferenceBoardWindow.ShouldClearDragForLostCapture(null, activeHandle));
            Assert.False(ReferenceBoardWindow.ShouldClearDragForLostCapture(activeHandle, otherHandle));
        });
    }

    [Fact]
    public void Move_PlacesThePickedItemWhereTheNextClickLands()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "a.png");
        using (var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Teal, 16, 8))
            image.Write(path);

        WindowThread.Run(() =>
        {
            var window = new ReferenceBoardWindow();
            try
            {
                window.AddFiles([path]);
                var item = Assert.IsType<Border>(window.SelectedItem);

                window.StartPlacingSelected();
                Assert.Equal(Images.Localization.Strings.ReferenceBoardMoveStatus, Assert.IsType<TextBlock>(window.FindName("StatusText")).Text);
                window.PlaceSelectedAt(new Point(1000, 800));

                var width = item.ActualWidth > 0 ? item.ActualWidth : item.Width;
                var height = item.ActualHeight > 0 ? item.ActualHeight : item.Height;
                Assert.Equal(1000 - (width / 2), Canvas.GetLeft(item), 3);
                Assert.Equal(800 - (height / 2), Canvas.GetTop(item), 3);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void ClearBoard_EmptiesItAtOnceAndUndoPutsEveryItemBack()
    {
        using var temp = TestDirectory.Create();
        var images = new[] { "a.png", "b.png" }.Select(name =>
        {
            var path = Path.Combine(temp.Path, name);
            using var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Teal, 16, 8);
            image.Write(path);
            return path;
        }).ToArray();

        WindowThread.Run(() =>
        {
            var window = new ReferenceBoardWindow();
            try
            {
                window.AddFiles(images);
                var canvas = Assert.IsType<Canvas>(window.FindName("BoardCanvas"));
                var items = canvas.Children.Cast<UIElement>().ToArray();
                Assert.Equal(2, items.Length);

                window.ClearBoard();

                Assert.Empty(canvas.Children);
                Assert.True(window.StatusUndo.IsAvailable);
                window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                Assert.Same(window.StatusUndo.UndoCommand, Assert.IsType<Button>(window.FindName("StatusUndoButton")).Command);

                window.StatusUndo.UndoCommand.Execute(null);

                Assert.Equal(items, canvas.Children.Cast<UIElement>());
                Assert.False(window.StatusUndo.IsAvailable);
                Assert.Equal(Images.Localization.Strings.ReferenceBoardRestored, Assert.IsType<TextBlock>(window.FindName("StatusText")).Text);
            }
            finally
            {
                window.Close();
            }
        });
    }


    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            throw failure;
    }
}
