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
    public void Resize_PutsTheGroupsCornerWhereTheNextClickLands_AndNeverBelowItsSmallestSize()
    {
        WindowThread.Run(() =>
        {
            var window = new ReferenceBoardWindow();
            try
            {
                window.AddGroup();
                var group = Assert.IsType<Border>(window.SelectedItem);
                var left = Canvas.GetLeft(group);
                var top = Canvas.GetTop(group);

                window.StartResizingSelected();
                Assert.Equal(Images.Localization.Strings.ReferenceBoardResizeStatus, Assert.IsType<TextBlock>(window.FindName("StatusText")).Text);
                window.ResizeSelectedTo(new Point(left + 700, top + 450));
                Assert.Equal(700, group.Width, 3);
                Assert.Equal(450, group.Height, 3);

                window.StartResizingSelected();
                window.ResizeSelectedTo(new Point(left + 10, top + 10));
                Assert.Equal(280, group.Width, 3);
                Assert.Equal(190, group.Height, 3);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void ADivider_MovesFromItsContextMenu_TheWayItsArrowKeysMoveIt()
    {
        WindowThread.Run(() =>
        {
            var grid = new Grid();
            var side = new ColumnDefinition { Width = new GridLength(200), MinWidth = 120 };
            grid.ColumnDefinitions.Add(side);
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var splitter = new GridSplitter { Style = (Style)Application.Current.FindResource("VerticalGridSplitter") };
            Grid.SetColumn(splitter, 1);
            grid.Children.Add(splitter);
            // Its own window handle, never shown. A Window won't do: once any window test has run, the
            // shared Application counts as shutting down and Show() quietly does nothing.
            const int popupNotVisible = unchecked((int)0x80000000);
            using var source = new System.Windows.Interop.HwndSource(
                new System.Windows.Interop.HwndSourceParameters("divider", 800, 300) { WindowStyle = popupNotVisible, PositionX = -20000, PositionY = -20000 })
            {
                RootVisual = grid,
            };
            grid.UpdateLayout();
            var menu = Assert.IsType<ContextMenu>(splitter.ContextMenu);
            var items = menu.Items.Cast<MenuItem>().ToArray();
            Assert.Equal(
                new[] { Images.Localization.Strings.SplitterMoveLeft, Images.Localization.Strings.SplitterMoveRight },
                items.Select(item => (string)item.Header).ToArray());

            var moveLeft = Assert.IsAssignableFrom<System.Windows.Input.RoutedCommand>(items[0].Command);
            var moveRight = Assert.IsAssignableFrom<System.Windows.Input.RoutedCommand>(items[1].Command);
            moveRight.Execute(null, splitter);
            grid.UpdateLayout();
            var step = splitter.KeyboardIncrement * Images.Services.GridSplitterNudge.StepsPerClick;
            Assert.Equal(200 + step, side.ActualWidth, 1);

            // Left clicks walk it back past where it started, but never below the column's MinWidth.
            for (var click = 0; click < 4; click++)
            {
                moveLeft.Execute(null, splitter);
                grid.UpdateLayout();
            }

            Assert.Equal(120, side.ActualWidth, 1);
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
            finally
            {
                WindowThread.EndDispatcher();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            throw failure;
    }
}
