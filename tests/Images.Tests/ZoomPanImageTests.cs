using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Images.Controls;
using Images.Services;

namespace Images.Tests;

public sealed class ZoomPanImageTests
{
    [Fact]
    public void StaticBitmap_UsesLiveSkiaPresenter()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeBitmap() };
            Arrange(control, 400, 300);

            Assert.True(control.IsSkiaStaticRendererActive);
        });
    }

    // V140-385: losing the mouse mid-pan ends the pan, so the window can take the drag and the
    // picture doesn't follow the pointer afterwards with no button down.
    [Fact]
    public void LosingTheMouseMidPan_EndsThePan()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeBitmap() };
            var dragStart = typeof(ZoomPanImage).GetField("_dragStart", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            dragStart.SetValue(control, new Point(10, 10));

            control.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.LostMouseCaptureEvent });

            Assert.Null(dragStart.GetValue(control));
        });
    }

    [Fact]
    public void Wheel_EightSmallStepsZoomLikeOneNotch()
    {
        RunOnSta(() =>
        {
            var fine = new ZoomPanImage { Source = MakeBitmap() };
            var notched = new ZoomPanImage { Source = MakeBitmap() };
            Arrange(fine, 400, 300);
            Arrange(notched, 400, 300);

            for (var i = 0; i < 8; i++)
                Wheel(fine, 15);
            Wheel(notched, 120);

            Assert.Equal(1.15, notched.GetViewState().Scale, precision: 6);
            Assert.Equal(notched.GetViewState().Scale, fine.GetViewState().Scale, precision: 6);
        });
    }

    // V30-32: a synced view has to land on the same photo point in windows of different sizes and shapes.
    [Fact]
    public void SyncedView_CentresTheSamePhotoPointInADifferentSizedWindow()
    {
        RunOnSta(() =>
        {
            var source = new ZoomPanImage { Source = MakeBitmap() };
            var target = new ZoomPanImage { Source = MakeBitmap() };
            Arrange(source, 400, 300);
            Arrange(target, 1000, 500);
            source.SetViewState(new ZoomPanViewState(3, 40, -25));

            target.ApplySyncedView(source.GetSyncedView()!.Value);

            static Point CentrePixel(ZoomPanImage control)
            {
                var matrix = control.GetImageToViewportMatrix();
                matrix.Invert();
                return matrix.Transform(new Point(control.ActualWidth / 2, control.ActualHeight / 2));
            }
            var expected = CentrePixel(source);
            var actual = CentrePixel(target);
            Assert.Equal(3, target.GetViewState().Scale, precision: 9);
            Assert.Equal(expected.X, actual.X, precision: 9);
            Assert.Equal(expected.Y, actual.Y, precision: 9);
            Assert.NotEqual(1, expected.X, precision: 3);
        });
    }

    // Wheel navigation is a setting, so a test covers the step and that zoom is left alone.
    [Fact]
    public void WheelNavigation_StepsPicturesOncePerNotchAndLeavesZoomAlone()
    {
        RunOnSta(() =>
        {
            var next = new CountingCommand();
            var previous = new CountingCommand();
            var control = new ZoomPanImage
            {
                Source = MakeBitmap(),
                WheelNavigates = true,
                WheelNextCommand = next,
                WheelPreviousCommand = previous
            };
            Arrange(control, 400, 300);

            Wheel(control, -120);
            for (var i = 0; i < 8; i++)
                Wheel(control, 15);

            Assert.Equal(1, next.Count);
            Assert.Equal(1, previous.Count);
            Assert.Equal(1.0, control.GetViewState().Scale, precision: 6);
        });
    }

    private sealed class CountingCommand : ICommand
    {
        public int Count { get; private set; }
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => Count++;
    }

    private static void Wheel(UIElement element, int delta)
        => element.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent
        });

    // A picture twice as wide as it is tall, in a 400 by 300 view: it fills 400 by 200 in the
    // middle, and the 50 pixel bands above and below it are letterbox.
    private static readonly Point PictureMiddle = new(200, 150);
    private static readonly Point AboveThePicture = new(200, 20);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StillPhoto_TakesThePointerOnThePictureAndLetsTheLetterboxThrough(bool inverted)
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeSolid(200, 100), InvertColors = inverted };
            Hosted(control, (host, behind) =>
            {
                Assert.True(control.IsSkiaStaticRendererActive);
                Assert.True(IsInside(control, HitAt(host, PictureMiddle)));
                Assert.Same(behind, HitAt(host, AboveThePicture));

                // Zoomed by 15 percent the picture reaches 35 pixels from the top.
                control.SetViewState(new ZoomPanViewState(1.15, 0, 0));
                control.UpdateLayout();
                Assert.True(IsInside(control, HitAt(host, new Point(200, 40))));
                Assert.Same(behind, HitAt(host, AboveThePicture));
            });
        });
    }

    [Fact]
    public void ZoomedIn_PanButtonsMoveThePictureWithoutADrag()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeSolid(200, 100) };
            Hosted(control, (_, _) =>
            {
                Assert.Equal(Visibility.Collapsed, control.PanPad.Visibility);
                control.SetViewState(new ZoomPanViewState(2, 0, 0));
                Assert.Equal(Visibility.Visible, control.PanPad.Visibility);

                var left = control.PanPad.Children.OfType<Button>()
                    .Single(button => System.Windows.Automation.AutomationProperties.GetName(button) == Images.Localization.Strings.ZoomPanLeft);
                left.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.Equal(0.2 * control.ActualWidth, control.GetViewState().TranslateX, precision: 6);

                control.SetViewState(new ZoomPanViewState(1, 0, 0));
                Assert.Equal(Visibility.Collapsed, control.PanPad.Visibility);
            });
        });
    }

    [Fact]
    public void ZoomLock_KeepsTheSpotOnTheNextPicture_AndHoldsAnotherSizeInsideItsEdges()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeSolid(200, 100), PreserveViewOnSourceChange = true };
            Hosted(control, (_, _) =>
            {
                // 200 x 100 fits 400 x 200 in the 400 x 300 view.
                control.SetViewState(new ZoomPanViewState(2, 100, 40));
                control.Source = MakeSolid(200, 100, blue: 0x90);
                Assert.Equal(new ZoomPanViewState(2, 100, 40), control.GetViewState() with { Rotation = 0 });

                // 100 x 100 fits 300 x 300; at 2x the view's center can go 100 px either side.
                control.SetViewState(new ZoomPanViewState(2, 300, 0));
                control.Source = MakeSolid(100, 100);
                Assert.Equal(2, control.GetViewState().Scale);
                Assert.Equal(100, control.GetViewState().TranslateX, precision: 6);

                control.SetViewState(new ZoomPanViewState(2, 40, 30));
                control.Source = MakeSolid(200, 200);
                Assert.Equal(40, control.GetViewState().TranslateX, precision: 6);
                Assert.Equal(30, control.GetViewState().TranslateY, precision: 6);

                control.PreserveViewOnSourceChange = false;
                control.Source = MakeSolid(200, 100);
                Assert.Equal(0, control.GetViewState().TranslateX);
            });
        });
    }

    [Fact]
    public void HorizontalWheel_PansAZoomedPictureLikeAVerticalNotch_AndLeavesAFittedOneAlone()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeSolid(200, 100) };
            Hosted(control, (_, _) =>
            {
                Assert.False(control.PanHorizontalWheel(120));
                Assert.Equal(0, control.GetViewState().TranslateX);

                control.SetViewState(new ZoomPanViewState(2, 0, 0));
                Assert.True(control.PanHorizontalWheel(120));
                Assert.Equal(-80, control.GetViewState().TranslateX, precision: 6);
                Assert.True(control.PanHorizontalWheel(-60));
                Assert.Equal(-40, control.GetViewState().TranslateX, precision: 6);
                Assert.Equal(0, control.GetViewState().TranslateY);
            });
        });
    }

    [Fact]
    public void StillPhoto_OneWheelNotchOverThePictureZoomsIt()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeSolid(200, 100) };
            Hosted(control, (host, _) =>
            {
                var hit = Assert.IsAssignableFrom<UIElement>(HitAt(host, PictureMiddle));

                Wheel(hit, 120);

                Assert.Equal(1.15, control.GetViewState().Scale, precision: 6);
                Assert.True(IsInside(control, HitAt(host, PictureMiddle)));
            });
        });
    }

    [Fact]
    public void StillPhoto_MiddleButtonOverThePictureShowsTheLoupe()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeSolid(200, 100) };
            Hosted(control, (host, _) =>
            {
                var hit = Assert.IsAssignableFrom<UIElement>(HitAt(host, PictureMiddle));

                hit.RaiseEvent(MiddleButtonEvent(hit, Mouse.MouseDownEvent));

                Assert.True(control.IsLoupeActive);
            });
        });
    }

    [Fact]
    public void Animation_TakesThePointerOnThePictureAndLetsTheLetterboxThrough()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeSolid(200, 100) };
            control.Animation = new AnimationSequence(
                [MakeSolid(200, 100), MakeSolid(200, 100)],
                [TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(40)],
                loopCount: 0);
            Hosted(control, (host, behind) =>
            {
                Assert.False(control.IsSkiaStaticRendererActive);
                Assert.True(IsInside(control, HitAt(host, PictureMiddle)));
                Assert.Same(behind, HitAt(host, AboveThePicture));
            });
        });
    }

    [Fact]
    public void TilePyramid_TakesThePointerOverThePicture_AndLetsTheLetterboxThrough()
    {
        RunOnSta(() =>
        {
            var placeholder = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
            placeholder.Freeze();
            var control = new ZoomPanImage
            {
                Source = placeholder,
                TilePyramid = new TilePyramidInfo("source.png", "cache", 4096, 1024, 256, 1, 12, 96),
            };
            Hosted(control, (host, behind) =>
            {
                // A 4:1 panorama in the 400 x 300 host is a 400 x 100 band from y = 100 to y = 200.
                var hit = Assert.IsAssignableFrom<UIElement>(HitAt(host, PictureMiddle));
                Assert.True(IsInside(control, hit));
                Assert.True(IsInside(control, HitAt(host, new Point(8, 150))));
                Assert.True(IsInside(control, HitAt(host, new Point(392, 150))));
                Assert.Same(behind, HitAt(host, new Point(200, 60)));
                Assert.Same(behind, HitAt(host, new Point(200, 240)));

                Wheel(hit, 120);
                Assert.Equal(1.15, control.GetViewState().Scale, precision: 6);
            });
        });
    }

    [Fact]
    public void RedrawnDrawing_TakesThePointerOnThePictureAndLetsTheLetterboxThrough()
    {
        RunOnDispatcher(() =>
        {
            var loaded = ImageLoader.LoadRasterBytes(
                """<svg xmlns="http://www.w3.org/2000/svg" width="40" height="20"><rect width="40" height="20" fill="#fff"/></svg>"""u8.ToArray(),
                "wide.svg",
                ".svg");
            var control = new ZoomPanImage { Source = loaded.Image, Drawing = loaded.Drawing };
            Hosted(control, (host, behind) =>
            {
                WaitForRedraw(control, 400);
                Assert.True(IsInside(control, HitAt(host, PictureMiddle)));
                Assert.Same(behind, HitAt(host, AboveThePicture));
            });
        });
    }

    /// <summary>
    /// Puts the control over a backdrop in a window handle that is never shown, as the main
    /// window puts the canvas over its stage frame. A handle makes the Skia presenter paint.
    /// </summary>
    private static void Hosted(ZoomPanImage control, Action<HwndSource, Border> test, double width = 400, double height = 300)
    {
        var behind = new Border { Background = Brushes.Gray };
        var root = new Grid { Width = width, Height = height };
        root.Children.Add(behind);
        root.Children.Add(control);
        using var host = new HwndSource(new HwndSourceParameters("canvas") { ParentWindow = new IntPtr(-3), WindowStyle = 0 })
        {
            RootVisual = root,
        };
        root.UpdateLayout();
        root.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
        root.UpdateLayout();
        test(host, behind);
    }

    private static DependencyObject? HitAt(HwndSource host, Point point)
        => ((UIElement)host.RootVisual).InputHitTest(point) as DependencyObject;

    private static bool IsInside(ZoomPanImage control, DependencyObject? element)
        => element is not null && (ReferenceEquals(control, element) || control.IsAncestorOf(element));

    private static BitmapSource MakeSolid(int width, int height, byte blue = 0x40)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = blue;
            pixels[i + 1] = 0x80;
            pixels[i + 2] = 0xC0;
            pixels[i + 3] = 0xFF;
        }

        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    // 2000 one-pixel columns, black and white in turn, 200 rows tall. In a 400 by 300 view the
    // fitted picture is 400 by 40, so five columns share each screen pixel. At 100% it is
    // 2000 by 200 from x = -800, so screen pixel x shows column x + 800, black when x is even.
    private static BitmapSource MakeStripes(int width = 2000, int height = 200)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var white = (byte)((i / 4 % width) % 2 == 0 ? 0 : 255);
            pixels[i] = pixels[i + 1] = pixels[i + 2] = white;
            pixels[i + 3] = 0xFF;
        }

        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    [Fact]
    public void FittedStripes_AreDrawnBySkia()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeStripes() };
            Hosted(control, (_, _) =>
            {
                Assert.True(control.IsSkiaStaticRendererActive);
                // Five columns to a pixel average out to gray, and every pixel of the row is painted.
                Assert.All(MiddleRow(control), value => Assert.InRange(value, 64, 192));
            });
        });
    }

    [Fact]
    public void AQuarterTurn_FitsTheTurnedPicture_AndEveryZoomModeUsesTheTurnedSides()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeSolid(1500, 1000) };
            Hosted(control, (_, _) =>
            {
                control.Rotation = 90;

                // Upright in a 400 x 300 view: 200 x 300, where 3:2 as it lies is drawn 400 x 267.
                var state = control.GetViewState();
                Assert.Equal(0.75, state.Scale, precision: 6);
                var matrix = ImageViewportTransform.Calculate(1500, 1000, control.ActualWidth, control.ActualHeight, state.Scale, state.TranslateX, state.TranslateY, 90, false, false);
                foreach (var corner in new[] { new Point(0, 0), new Point(1500, 0), new Point(0, 1000), new Point(1500, 1000) })
                {
                    var onScreen = matrix.Transform(corner);
                    Assert.InRange(onScreen.X, -0.01, control.ActualWidth + 0.01);
                    Assert.InRange(onScreen.Y, -0.01, control.ActualHeight + 0.01);
                }

                control.SetZoomMode(ZoomPanImage.ZoomMode.FitWidth);
                Assert.Equal(1.5, control.GetViewState().Scale, precision: 6);
                control.SetZoomMode(ZoomPanImage.ZoomMode.FitHeight);
                Assert.Equal(0.75, control.GetViewState().Scale, precision: 6);
                control.SetZoomMode(ZoomPanImage.ZoomMode.Fill);
                Assert.Equal(1.5, control.GetViewState().Scale, precision: 6);

                control.SetZoomMode(ZoomPanImage.ZoomMode.Fit);
                control.Rotation = 180;
                Assert.Equal(1.0, control.GetViewState().Scale, precision: 6);
            });
        });
    }

    [Fact]
    public void DontEnlargeSmallPictures_OpensASmallPictureAtOneHundredPercentInTheMiddle()
    {
        RunOnSta(() =>
        {
            // 100 one-pixel columns, 40 rows: Fit would draw it 400 by 160 in a 400 by 300 view.
            var control = new ZoomPanImage { DontEnlargeSmallPictures = true, Source = MakeStripes(100, 40) };
            Hosted(control, (_, _) =>
            {
                var deviceScale = VisualTreeHelper.GetDpi(control).DpiScaleX;
                var matrix = control.GetImageToViewportMatrix();
                var topLeft = matrix.Transform(new Point(0, 0));
                var bottomRight = matrix.Transform(new Point(100, 40));
                Assert.Equal(100 / deviceScale, bottomRight.X - topLeft.X, precision: 3);
                Assert.Equal(40 / deviceScale, bottomRight.Y - topLeft.Y, precision: 3);
                Assert.Equal(control.ActualWidth / 2, (topLeft.X + bottomRight.X) / 2, precision: 3);
                Assert.Equal(control.ActualHeight / 2, (topLeft.Y + bottomRight.Y) / 2, precision: 3);

                // One picture pixel to each screen pixel: every column keeps its own colour.
                control.UpdateLayout();
                var row = MiddleRow(control, deviceScale);
                var left = (int)Math.Round(topLeft.X * deviceScale);
                for (var x = 0; x < 100; x++)
                    AssertNear(x % 2 == 0 ? 0 : 255, row[left + x], x);
            });
        });
    }

    [Fact]
    public void DontEnlargeSmallPictures_StillFitsALargePicture_AndTurningItOffEnlargesASmallOne()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { DontEnlargeSmallPictures = true, Source = MakeSolid(1500, 1000) };
            Hosted(control, (_, _) =>
            {
                Assert.Equal(new ZoomPanViewState(1, 0, 0), control.GetViewState());

                control.Source = MakeSolid(100, 40);
                Assert.True(control.GetViewState().Scale < 1);

                control.DontEnlargeSmallPictures = false;
                Assert.Equal(new ZoomPanViewState(1, 0, 0), control.GetViewState());

                control.DontEnlargeSmallPictures = true;
                control.SetZoomMode(ZoomPanImage.ZoomMode.Fit);
                var bottomRight = control.GetImageToViewportMatrix().Transform(new Point(100, 40));
                var topLeft = control.GetImageToViewportMatrix().Transform(new Point(0, 0));
                Assert.Equal(100 / VisualTreeHelper.GetDpi(control).DpiScaleX, bottomRight.X - topLeft.X, precision: 3);
            });
        });
    }

    // V140-358: a small picture at its capped fit is at fit, not zoomed. Another window takes the view
    // at its own fit (the projector shows 100%), and zoom lock opens the next big photo at fit.
    [Fact]
    public void DontEnlargeSmallPictures_ACappedFitIsNotZoomed_ForSyncedWindowsAndZoomLock()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { DontEnlargeSmallPictures = true, PreserveViewOnSourceChange = true, Source = MakeSolid(100, 75) };
            var projector = new ZoomPanImage { DontEnlargeSmallPictures = true, Source = MakeSolid(100, 75) };
            Arrange(control, 400, 300);
            Arrange(projector, 1600, 1200);
            var capped = control.GetViewState().Scale;

            Assert.True(capped < 1);
            Assert.False(control.IsZoomed);
            Assert.Equal(1, control.GetSyncedView()!.Value.Scale, precision: 6);

            projector.ApplySyncedView(control.GetSyncedView()!.Value);
            var matrix = projector.GetImageToViewportMatrix();
            Assert.Equal(100 / VisualTreeHelper.GetDpi(projector).DpiScaleX,
                matrix.Transform(new Point(100, 75)).X - matrix.Transform(new Point(0, 0)).X, precision: 3);
            Assert.False(projector.IsZoomed);

            control.Source = MakeSolid(6000, 4500);

            Assert.Equal(1, control.GetViewState().Scale, precision: 6);
            Assert.False(control.IsZoomed);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StripesAtOneHundredPercent_ShowEveryColumn(bool inverted)
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeStripes(), InvertColors = inverted };
            Hosted(control, (_, _) =>
            {
                control.OneToOne();
                control.UpdateLayout();

                // Captured in screen pixels: 1:1 means one picture pixel to each of them, whatever
                // the display's scaling (this PC runs at 125%).
                var row = MiddleRow(control, VisualTreeHelper.GetDpi(control).DpiScaleX);
                for (var x = 0; x < row.Length; x++)
                    AssertNear((x % 2 == 0) != inverted ? 0 : 255, row[x], x);
            });
        });
    }

    [Fact]
    public void StripesAtTwoHundredPercent_KeepTheirContrast()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeStripes() };
            Hosted(control, (_, _) =>
            {
                control.SetViewState(new ZoomPanViewState(10, 0, 0));
                control.UpdateLayout();

                // Smooth scaling blends neighbouring columns at their shared edge, but each
                // column keeps its own light or dark pixels instead of a flat gray.
                var row = MiddleRow(control);
                Assert.True(row.Max() - row.Min() > 100, $"The stripes came out between {row.Min()} and {row.Max()}.");
                for (var x = 0; x + 2 < row.Length; x += 2)
                    Assert.True(Math.Abs(row[x] - row[x + 2]) > 100, $"Pixels {x} and {x + 2} are {row[x]} and {row[x + 2]}.");
            });
        });
    }

    [Fact]
    public void StripesAtTwoHundredPercent_WithNearestNeighbourScaling_HaveHardEdges()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeStripes(), UseNearestNeighborScaling = true };
            Hosted(control, (_, _) =>
            {
                control.SetViewState(new ZoomPanViewState(10, 0, 0));
                control.UpdateLayout();

                // 4000 pixels wide from x = -1800: screen pixel x shows column (x + 1800) / 2.
                var row = MiddleRow(control);
                for (var x = 0; x < row.Length; x++)
                    AssertNear((x + 1800) / 2 % 2 == 0 ? 0 : 255, row[x], x);
            });
        });
    }

    [Fact]
    public void ZoomingJustPastFit_KeepsThePictureInPlace()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeSolid(200, 100) };
            Hosted(control, (_, _) =>
            {
                Assert.True(control.IsSkiaStaticRendererActive);
                var fitted = OpaqueBounds(control);
                Assert.Equal(new Int32Rect(0, 50, 400, 200), fitted);

                control.SetViewState(new ZoomPanViewState(1.0002, 0, 0));
                control.UpdateLayout();

                Assert.False(control.IsSkiaStaticRendererActive);
                Assert.Equal(fitted, OpaqueBounds(control));

                control.ResetView();
                control.UpdateLayout();
                Assert.True(control.IsSkiaStaticRendererActive);
                Assert.Equal(fitted, OpaqueBounds(control));
            });
        });
    }

    [Fact]
    public void BackAtFit_SkiaShowsAPictureThatArrivedWhileZoomedIn()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeSolid(200, 100), PreserveViewOnSourceChange = true };
            Hosted(control, (_, _) =>
            {
                control.SetViewState(new ZoomPanViewState(2, 0, 0));
                control.UpdateLayout();
                control.Source = MakeSolid(200, 100, blue: 0xF0);
                control.UpdateLayout();

                control.ResetView();
                control.UpdateLayout();

                Assert.True(control.IsSkiaStaticRendererActive);
                var row = MiddleRow(control);
                for (var x = 0; x < row.Length; x++)
                    AssertNear(0xF0, row[x], x);
            });
        });
    }

    [Fact]
    public void BackAtFit_SkiaFillsAViewThatWasResizedWhileZoomedIn()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeSolid(200, 100) };
            Hosted(control, (_, _) =>
            {
                control.SetViewState(new ZoomPanViewState(2, 0, 0));
                control.UpdateLayout();
                var root = (Grid)control.Parent;
                root.Width = 300;
                root.UpdateLayout();

                control.ResetView();
                control.UpdateLayout();

                Assert.True(control.IsSkiaStaticRendererActive);
                Assert.Equal(new Int32Rect(0, 75, 300, 150), OpaqueBounds(control));
            });
        });
    }

    [Fact]
    public void ClearPhoto_ShowsTheTransparencyGridAtFitAndZoomedIn()
    {
        RunOnSta(() =>
        {
            var clear = BitmapSource.Create(200, 100, 96, 96, PixelFormats.Bgra32, null, new byte[200 * 100 * 4], 800);
            clear.Freeze();
            var control = new ZoomPanImage { Source = clear, ShowTransparencyGrid = true };
            Hosted(control, (_, _) =>
            {
                Assert.True(control.IsSkiaStaticRendererActive);
                AssertGrid(MiddleRow(control));

                control.SetViewState(new ZoomPanViewState(2, 0, 0));
                control.UpdateLayout();

                Assert.False(control.IsSkiaStaticRendererActive);
                AssertGrid(MiddleRow(control));
            });
        });

        // The blue of the grid's two colours.
        static void AssertGrid(byte[] row)
        {
            for (var x = 0; x < row.Length; x++)
                Assert.True(Math.Abs(row[x] - 0x2E) <= 3 || Math.Abs(row[x] - 0x40) <= 3, $"Pixel {x} is {row[x]}, not a grid colour.");
        }
    }

    [Fact]
    public void MarqueeLoupeAndCheckerboard_FollowTheTheme_IncludingALiveSwitch()
    {
        RunOnSta(() =>
        {
            var clear = BitmapSource.Create(200, 100, 96, 96, PixelFormats.Bgra32, null, new byte[200 * 100 * 4], 800);
            clear.Freeze();
            var control = new ZoomPanImage { Source = clear, ShowTransparencyGrid = true };
            control.Resources.MergedDictionaries.Add(Theme(Color.FromRgb(0x10, 0x20, 0x30), 0x11, 0x22));
            Hosted(control, (_, _) =>
            {
                AssertTheme(Color.FromRgb(0x10, 0x20, 0x30), 0x11, 0x22);

                control.Resources.MergedDictionaries[0] = Theme(Color.FromRgb(0xA0, 0xB0, 0xC0), 0xEE, 0xCC);
                control.UpdateLayout();

                AssertTheme(Color.FromRgb(0xA0, 0xB0, 0xC0), 0xEE, 0xCC);
            });

            void AssertTheme(Color accent, byte blueA, byte blueB)
            {
                Assert.Equal(accent, ((SolidColorBrush)control.ZoomSelectionMarquee.Stroke).Color);
                Assert.Equal(Color.FromArgb(0x33, accent.R, accent.G, accent.B), ((SolidColorBrush)control.ZoomSelectionMarquee.Fill).Color);
                Assert.Equal(accent, ((SolidColorBrush)control.LoupeRing.Stroke).Color);
                var row = MiddleRow(control);
                for (var x = 0; x < row.Length; x++)
                    Assert.True(Math.Abs(row[x] - blueA) <= 3 || Math.Abs(row[x] - blueB) <= 3, $"Pixel {x} is {row[x]}, not this theme's grid.");
            }
        });

        // The keys the themes define; the grid colours differ only in blue, which MiddleRow reads.
        static ResourceDictionary Theme(Color accent, byte blueA, byte blueB) => new()
        {
            ["ZoomSelectionBrush"] = new SolidColorBrush(accent),
            ["ZoomSelectionFillBrush"] = new SolidColorBrush(Color.FromArgb(0x33, accent.R, accent.G, accent.B)),
            ["TransparencyGridAColor"] = Color.FromRgb(0x50, 0x50, blueA),
            ["TransparencyGridBColor"] = Color.FromRgb(0x50, 0x50, blueB),
        };
    }

    [Fact]
    public void PanningAZoomedPhoto_ShowsTheDecodedBitmapItself()
    {
        RunOnSta(() =>
        {
            var photo = MakeSolid(6000, 4000);
            var control = new ZoomPanImage { Source = photo };
            Hosted(control, (_, _) =>
            {
                control.OneToOne();
                control.UpdateLayout();

                // The compositor samples the decoded 24 MP bitmap under the zoom transform, so a
                // pan only moves a transform: nothing is painted again or copied per step.
                for (var i = 0; i < 20; i++)
                {
                    control.PanBy(15, -10);
                    control.UpdateLayout();
                }

                Assert.False(control.IsSkiaStaticRendererActive);
                var shown = Assert.Single(FindImages(control), image => image.IsVisible && image.Source is not null);
                Assert.Same(photo, shown.Source);
            }, 1920, 1080);
        });
    }

    private static void AssertNear(int expected, byte actual, int x)
        => Assert.True(Math.Abs(expected - actual) <= 8, $"Pixel {x} is {actual} instead of {expected}.");

    // The blue channel of the middle row as drawn, in 96 DPI pixels.
    private static byte[] MiddleRow(FrameworkElement element)
    {
        var (pixels, width, height) = RenderPixels(element);
        return Enumerable.Range(0, width).Select(x => pixels[(height / 2 * width + x) * 4]).ToArray();
    }

    // The same row at a display scale: 1.5 gives the screen pixels of a 150% display.
    private static byte[] MiddleRow(FrameworkElement element, double deviceScale)
    {
        var width = (int)Math.Round(element.ActualWidth * deviceScale);
        var height = (int)Math.Round(element.ActualHeight * deviceScale);
        var target = new RenderTargetBitmap(width, height, 96 * deviceScale, 96 * deviceScale, PixelFormats.Pbgra32);
        target.Render(element);
        var row = new byte[width * 4];
        target.CopyPixels(new Int32Rect(0, height / 2, width, 1), row, row.Length, 0);
        return Enumerable.Range(0, width).Select(x => row[x * 4]).ToArray();
    }

    // The smallest box holding every pixel that is at least half opaque.
    private static Int32Rect OpaqueBounds(FrameworkElement element)
    {
        var (pixels, width, height) = RenderPixels(element);
        int left = width, top = height, right = -1, bottom = -1;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (pixels[(y * width + x) * 4 + 3] < 128)
                    continue;
                left = Math.Min(left, x);
                top = Math.Min(top, y);
                right = Math.Max(right, x);
                bottom = Math.Max(bottom, y);
            }
        }

        return right < 0 ? Int32Rect.Empty : new Int32Rect(left, top, right - left + 1, bottom - top + 1);
    }

    private static (byte[] Pixels, int Width, int Height) RenderPixels(FrameworkElement element)
    {
        var width = (int)Math.Round(element.ActualWidth);
        var height = (int)Math.Round(element.ActualHeight);
        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(element);
        var pixels = new byte[width * height * 4];
        target.CopyPixels(pixels, width * 4, 0);
        return (pixels, width, height);
    }

    [Fact]
    public void ClearingStaticBitmap_ClearsSkiaPresenter()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeBitmap() };
            control.Source = null;

            Assert.False(control.IsSkiaStaticRendererActive);
        });
    }

    [Fact]
    public void Animation_UsesWpfFallbackAndRestoresSkiaForStillImage()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeBitmap() };
            control.Animation = new AnimationSequence(
                [MakeBitmap(), MakeBitmap()],
                [TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(40)],
                loopCount: 0);

            Assert.False(control.IsSkiaStaticRendererActive);

            control.Animation = null;
            Assert.True(control.IsSkiaStaticRendererActive);
        });
    }

    [Fact]
    public void TilePyramid_UsesTileFallbackAndRestoresSkiaWhenCleared()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeBitmap() };
            control.TilePyramid = new TilePyramidInfo(
                "source.png", "cache", 2048, 1024, 256, 1, 11, 64);

            Assert.False(control.IsSkiaStaticRendererActive);

            control.TilePyramid = null;
            Assert.True(control.IsSkiaStaticRendererActive);
        });
    }

    [Fact]
    public void InvertColors_KeepsLiveSkiaPresenter()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeBitmap() };

            control.InvertColors = true;

            Assert.True(control.IsSkiaStaticRendererActive);
        });
    }

    [Fact]
    public void PreserveViewOnSourceChange_KeepsZoomAndCentersPanForNewImage()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { PreserveViewOnSourceChange = true };
            Arrange(control, 400, 300);
            control.SetViewState(new ZoomPanViewState(3, 48, -32));

            control.Source = MakeBitmap();

            Assert.Equal(new ZoomPanViewState(3, 0, 0), control.GetViewState());
        });
    }

    [Fact]
    public void SourceChange_WithoutPreserve_ResetsView()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage();
            Arrange(control, 400, 300);
            control.SetViewState(new ZoomPanViewState(3, 48, -32));

            control.Source = MakeBitmap();

            Assert.Equal(new ZoomPanViewState(1, 0, 0), control.GetViewState());
        });
    }

    [Fact]
    public void AnalysisOverlaySource_IsExposedAsIndependentDisplayLayer()
    {
        RunOnSta(() =>
        {
            var source = MakeBitmap();
            var overlay = MakeBitmap();
            var control = new ZoomPanImage { Source = source, AnalysisOverlaySource = overlay };

            Assert.Same(source, control.Source);
            Assert.Same(overlay, control.AnalysisOverlaySource);
        });
    }

    [Theory]
    [InlineData("Bgra32", true)]
    [InlineData("Pbgra32", true)]
    [InlineData("Bgr32", false)]
    [InlineData("Bgr24", false)]
    public void HasAlphaChannel_DetectsAlphaCarryingFormats(string format, bool expected)
    {
        var pixelFormat = format switch
        {
            "Bgra32" => PixelFormats.Bgra32,
            "Pbgra32" => PixelFormats.Pbgra32,
            "Bgr32" => PixelFormats.Bgr32,
            _ => PixelFormats.Bgr24,
        };

        Assert.Equal(expected, ZoomPanImage.HasAlphaChannel(pixelFormat));
    }

    [Fact]
    public void ApplyZoomToViewportRect_CenteredBox_ScalesAndStaysCentered()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeBitmap() };
            Arrange(control, 400, 300);
            control.SetViewState(new ZoomPanViewState(1, 0, 0));

            // Centered 200x150 box in a 400x300 viewport -> 2x fill, still centered.
            control.ApplyZoomToViewportRect(new Rect(100, 75, 200, 150));

            var state = control.GetViewState();
            Assert.Equal(2.0, state.Scale, 3);
            Assert.Equal(0.0, state.TranslateX, 3);
            Assert.Equal(0.0, state.TranslateY, 3);
        });
    }

    [Fact]
    public void ApplyZoomToViewportRect_IgnoresClickSizedBox()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeBitmap() };
            Arrange(control, 400, 300);
            var before = new ZoomPanViewState(1.5, 10, -5);
            control.SetViewState(before);

            control.ApplyZoomToViewportRect(new Rect(50, 50, 3, 3));

            Assert.Equal(before, control.GetViewState());
        });
    }

    [Fact]
    public void ComputeLoupeViewbox_CenteredPoint_ReturnsCenteredRegion()
    {
        var box = ZoomPanImage.ComputeLoupeViewbox(50, 50, 100, 100, 20, 20);

        Assert.Equal(0.40, box.X, 3);
        Assert.Equal(0.40, box.Y, 3);
        Assert.Equal(0.20, box.Width, 3);
        Assert.Equal(0.20, box.Height, 3);
    }

    [Fact]
    public void ComputeLoupeViewbox_NearEdge_ClampsInsideBounds()
    {
        var box = ZoomPanImage.ComputeLoupeViewbox(0, 0, 100, 100, 20, 20);

        Assert.Equal(0.0, box.X, 3);
        Assert.Equal(0.0, box.Y, 3);
        Assert.True(box.X + box.Width <= 1.0 + 1e-9);
        Assert.True(box.Y + box.Height <= 1.0 + 1e-9);
    }

    [Fact]
    public void MiddleButton_TogglesLoupeActiveState()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeBitmap() };
            Arrange(control, 400, 300);

            control.RaiseEvent(MiddleButtonEvent(control, System.Windows.Input.Mouse.MouseDownEvent));
            Assert.True(control.IsLoupeActive);

            control.RaiseEvent(MiddleButtonEvent(control, System.Windows.Input.Mouse.MouseUpEvent));
            Assert.False(control.IsLoupeActive);
        });
    }

    [Fact]
    public void MiddleButton_DoesNotActivateLoupeForOnePixelPlaceholderSource()
    {
        RunOnSta(() =>
        {
            // Tile-backed (gigapixel) images expose a 1x1 placeholder; the loupe must not engage.
            var placeholder = BitmapSource.Create(
                1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 0, 0, 0, 0xFF }, 4);
            placeholder.Freeze();
            var control = new ZoomPanImage { Source = placeholder };
            Arrange(control, 400, 300);

            control.RaiseEvent(MiddleButtonEvent(control, System.Windows.Input.Mouse.MouseDownEvent));

            Assert.False(control.IsLoupeActive);
        });
    }

    [Fact]
    public void ToggleKeyboardLoupe_TurnsCenteredLoupeOnAndOff()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeBitmap() };
            Arrange(control, 400, 300);

            Assert.True(control.ToggleKeyboardLoupe());
            Assert.True(control.IsKeyboardLoupeActive);

            Assert.False(control.ToggleKeyboardLoupe());
            Assert.False(control.IsKeyboardLoupeActive);
        });
    }

    [Fact]
    public void ToggleKeyboardLoupe_IgnoresOnePixelPlaceholderSource()
    {
        RunOnSta(() =>
        {
            var placeholder = BitmapSource.Create(
                1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 0, 0, 0, 0xFF }, 4);
            placeholder.Freeze();
            var control = new ZoomPanImage { Source = placeholder };
            Arrange(control, 400, 300);

            Assert.False(control.ToggleKeyboardLoupe());
            Assert.False(control.IsKeyboardLoupeActive);
        });
    }

    [Fact]
    public void KeyboardLoupe_SurvivesMiddleButtonPointerLoupeRelease()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage { Source = MakeBitmap() };
            Arrange(control, 400, 300);
            Assert.True(control.ToggleKeyboardLoupe());

            // A held middle-button loupe overrides position, then releasing reverts to the
            // still-active centered keyboard loupe rather than hiding it.
            control.RaiseEvent(MiddleButtonEvent(control, System.Windows.Input.Mouse.MouseDownEvent));
            Assert.True(control.IsLoupeActive);
            control.RaiseEvent(MiddleButtonEvent(control, System.Windows.Input.Mouse.MouseUpEvent));

            Assert.False(control.IsLoupeActive);
            Assert.True(control.IsKeyboardLoupeActive);
        });
    }

    private static System.Windows.Input.MouseButtonEventArgs MiddleButtonEvent(UIElement source, RoutedEvent routed)
        => new(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Middle)
        {
            RoutedEvent = routed,
            Source = source,
        };

    private static BitmapSource MakeBitmap()
    {
        var bitmap = BitmapSource.Create(
            2, 2, 96, 96, PixelFormats.Bgra32, null,
            new byte[]
            {
                0xFF, 0x00, 0x00, 0xFF, 0x00, 0xFF, 0x00, 0x80,
                0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00
            },
            8);
        bitmap.Freeze();
        return bitmap;
    }

    [Fact]
    public void SizeChanged_PreservesUserModifiedViewState()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage();
            Arrange(control, 400, 300);

            control.SetViewState(new ZoomPanViewState(2.25, 48, -32));

            Arrange(control, 520, 360);

            Assert.Equal(new ZoomPanViewState(2.25, 48, -32), control.GetViewState());
        });
    }

    [Fact]
    public void SizeChanged_KeepsUntouchedFitStateAtFit()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage();
            Arrange(control, 400, 300);

            Arrange(control, 520, 360);

            Assert.Equal(new ZoomPanViewState(1, 0, 0), control.GetViewState());
        });
    }

    [Fact]
    public void RightDoubleClick_DoesNotResetViewState()
    {
        RunOnSta(() =>
        {
            var control = new ZoomPanImage();
            Arrange(control, 400, 300);
            var expected = new ZoomPanViewState(2, 24, -16);
            control.SetViewState(expected);

            var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right)
            {
                RoutedEvent = Control.MouseDoubleClickEvent,
                Source = control
            };
            control.RaiseEvent(args);

            Assert.False(args.Handled);
            Assert.Equal(expected, control.GetViewState());
        });
    }

    [Fact]
    public void ZoomedDrawing_IsRedrawnSharpAndStaysInPlace()
    {
        RunOnDispatcher(() =>
        {
            var loaded = LoadEdgeDrawing();
            var control = new ZoomPanImage { Source = loaded.Image, Drawing = loaded.Drawing };
            Arrange(control, 400, 300);
            control.SetViewState(new ZoomPanViewState(2, 30, -20));
            var matrix = control.GetImageToViewportMatrix();
            var place = PlaceOf(control, loaded.Image);

            WaitForRedraw(control, 800);

            Assert.Equal(new ZoomPanViewState(2, 30, -20), control.GetViewState());
            Assert.Equal(matrix, control.GetImageToViewportMatrix());
            var redrawnPlace = PlaceOf(control, control.RedrawnImage!);
            Assert.Equal(place.X, redrawnPlace.X, 6);
            Assert.Equal(place.Y, redrawnPlace.Y, 6);
            Assert.Equal(place.Width, redrawnPlace.Width, 6);
            Assert.Equal(place.Height, redrawnPlace.Height, 6);
            Assert.Same(loaded.Image, control.Source);
            Assert.False(control.IsSkiaStaticRendererActive);

            // The drawing has one hard edge. The original's few pixels spread it out.
            var stretched = new Image { Source = loaded.Image };
            Arrange(stretched, 800, 600);
            Assert.True(CountSoftPixels(stretched, 800, 600) > 8);
            Assert.InRange(CountSoftPixels(control, 400, 300), 0, 2);
        });
    }

    [Fact]
    public void RedrawnPicture_GoesAwayWithTheDrawingAndAtItsOwnSize()
    {
        RunOnDispatcher(() =>
        {
            var loaded = LoadEdgeDrawing();
            var control = new ZoomPanImage { Source = loaded.Image, Drawing = loaded.Drawing };
            Arrange(control, 200, 150);
            WaitForRedraw(control, 200);

            // The redraw counts device pixels: 10 percent of a 200 pixel view stays at or
            // under the 40 pixel source up to 200 percent DPI (400 pixels failed at 125).
            control.SetViewState(new ZoomPanViewState(0.1, 0, 0));
            Assert.Null(control.RedrawnImage);
            Assert.True(control.IsSkiaStaticRendererActive);

            control.SetViewState(new ZoomPanViewState(1, 0, 0));
            WaitForRedraw(control, 200);

            control.Source = MakeBitmap();
            Assert.Null(control.RedrawnImage);
            control.Drawing = null;
            Assert.Null(control.RedrawnImage);
            Assert.True(control.IsSkiaStaticRendererActive);
        });
    }

    [Fact]
    public void RedrawnPicture_FollowsInvertedColorsAndMakesRoomForTheFilesOwnPixels()
    {
        RunOnDispatcher(() =>
        {
            var loaded = LoadEdgeDrawing();
            var control = new ZoomPanImage { Source = loaded.Image, Drawing = loaded.Drawing };
            Arrange(control, 400, 300);
            WaitForRedraw(control, 400);
            Assert.Equal(0, FirstPixel(control.RedrawnImage!));

            control.InvertColors = true;
            Assert.Null(control.RedrawnImage);
            WaitForRedraw(control, 400);
            Assert.Equal(255, FirstPixel(control.RedrawnImage!));

            control.UseNearestNeighborScaling = true;
            Assert.Null(control.RedrawnImage);
        });
    }

    // V140-131: the proof is made off the UI thread and swapped in when ready, and turning it off restores the picture.
    [Fact]
    public void SoftProof_SwapsInTheProofedStillWhenReady_AndOffRestoresThePicture()
    {
        RunOnDispatcher(() =>
        {
            using var temp = TestDirectory.Create();
            var profilePath = System.IO.Path.Combine(temp.Path, "fogra39.icc");
            System.IO.File.WriteAllBytes(profilePath, ImageMagick.ColorProfiles.CoatedFOGRA39.ToByteArray());
            var proof = SoftProofService.Load(profilePath, SoftProofIntent.RelativeColorimetric, true, gamutWarning: true, null, out _)!;
            var bluePixels = new byte[20 * 10 * 4];
            for (var i = 0; i < bluePixels.Length; i += 4)
                (bluePixels[i], bluePixels[i + 3]) = (255, 255);
            var blue = BitmapSource.Create(20, 10, 96, 96, PixelFormats.Bgra32, null, bluePixels, 20 * 4);
            blue.Freeze();
            var control = new ZoomPanImage { Source = blue };

            control.SoftProof = proof;
            Assert.Same(blue, control.ShownStill);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (ReferenceEquals(control.ShownStill, blue))
            {
                Assert.True(DateTime.UtcNow < deadline, "The proof never arrived.");
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(20) };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    frame.Continue = false;
                };
                timer.Start();
                Dispatcher.PushFrame(frame);
            }

            var shown = Assert.IsAssignableFrom<BitmapSource>(control.ShownStill);
            var pixel = new byte[4];
            shown.CopyPixels(new Int32Rect(5, 5, 1, 1), pixel, 4, 0);
            // Pure blue is past a press's reach, so the gamut warning paints it: the theme's mauve when
            // an earlier test left the themed Application running, magenta with no theme.
            var warning = (control.TryFindResource("MauveBrush") as SolidColorBrush)?.Color ?? Colors.Magenta;
            Assert.Equal((warning.B, warning.G, warning.R), (pixel[0], pixel[1], pixel[2]));

            control.SoftProof = null;
            Assert.Same(blue, control.ShownStill);
        });
    }

    // Black on the left, white on the right.
    private static ImageLoader.LoadResult LoadEdgeDrawing()
        => ImageLoader.LoadRasterBytes(
            """<svg xmlns="http://www.w3.org/2000/svg" width="40" height="30"><rect width="40" height="30" fill="#fff"/><rect width="20" height="30" fill="#000"/></svg>"""u8.ToArray(),
            "edge.svg",
            ".svg");

    private static void WaitForRedraw(ZoomPanImage control, int width)
    {
        var expected = (int)Math.Round(width * VisualTreeHelper.GetDpi(control).DpiScaleX);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (control.RedrawnImage?.PixelWidth != expected)
        {
            Assert.True(DateTime.UtcNow < deadline, $"Not redrawn. It has {control.RedrawnImage?.PixelWidth} pixels instead of {expected}.");
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }

        control.UpdateLayout();
    }

    private static Rect PlaceOf(ZoomPanImage control, ImageSource source)
    {
        var image = Assert.Single(FindImages(control), image => ReferenceEquals(image.Source, source));
        return image.TransformToAncestor(control).TransformBounds(new Rect(image.RenderSize));
    }

    private static IEnumerable<Image> FindImages(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Image image)
                yield return image;
            foreach (var nested in FindImages(child))
                yield return nested;
        }
    }

    // How many pixels of the middle row are neither black nor white.
    private static int CountSoftPixels(Visual visual, int width, int height)
    {
        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        var row = new byte[width * 4];
        target.CopyPixels(new Int32Rect(0, height / 2, width, 1), row, row.Length, 0);
        return Enumerable.Range(0, width).Count(x => row[x * 4 + 3] == 255 && row[x * 4] is > 25 and < 230);
    }

    private static byte FirstPixel(BitmapSource bitmap)
    {
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
        return pixel[0];
    }

    private static void RunOnDispatcher(Action action)
        => RunOnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            action();
        });

    private static void Arrange(FrameworkElement element, double width, double height)
    {
        var size = new Size(width, height);
        element.Measure(size);
        element.Arrange(new Rect(size));
        element.UpdateLayout();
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
