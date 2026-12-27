using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Images.Localization;
using Images.Services;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class AnnotationsWindowTests
{
    [Fact]
    public void Constructor_PreservesMissingFileStatus()
    {
        WindowThread.Run(() =>
        {
            using var temp = TestDirectory.Create();
            var missing = Path.Combine(temp.Path, "missing.png");
            var window = new AnnotationsWindow(missing, _ => throw new InvalidOperationException("Should not apply."));
            try
            {
                var status = Assert.IsType<TextBlock>(window.FindName("StatusText"));
                var applyButton = Assert.IsType<Button>(window.FindName("ApplyButton"));

                Assert.Equal(Strings.AnnotationUnavailableMissingFile, status.Text);
                Assert.False(applyButton.IsEnabled);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // V140-267: redacting a lossy WebP warns that covering part of it may not hide everything.
    [Fact]
    public void RedactTool_OnALossyWebP_WarnsThatHiddenContentMayBeRecoverable()
    {
        WindowThread.Run(() =>
        {
            using var temp = TestDirectory.Create();
            var lossy = Path.Combine(temp.Path, "lossy.webp");
            var lossless = Path.Combine(temp.Path, "lossless.webp");
            using (var image = ExportEncoderServiceTests.SolidImage(40, 30))
            {
                image.Write(lossy, ImageMagick.MagickFormat.WebP);
                image.Settings.SetDefine(ImageMagick.MagickFormat.WebP, "lossless", true);
                image.Write(lossless, ImageMagick.MagickFormat.WebP);
            }

            var window = new AnnotationsWindow(lossy, _ => { });
            var losslessWindow = new AnnotationsWindow(lossless, _ => { });
            try
            {
                var warning = Assert.IsType<Border>(window.FindName("RedactWarningPanel"));
                Assert.Equal(Visibility.Collapsed, warning.Visibility);

                window.SelectTool(ImageAnnotationKind.Redact);
                Assert.Equal(Visibility.Visible, warning.Visibility);
                Assert.Equal(Strings.AnnotationRedactLossyWebPWarning, Assert.IsType<TextBlock>(window.FindName("RedactWarningText")).Text);
                Assert.Equal(Strings.AnnotationRedactToolStatus, Assert.IsType<TextBlock>(window.FindName("ToolStatusText")).Text);

                window.SelectTool(ImageAnnotationKind.Blur);
                Assert.Equal(Visibility.Collapsed, warning.Visibility);

                losslessWindow.SelectTool(ImageAnnotationKind.Redact);
                Assert.Equal(Visibility.Collapsed, Assert.IsType<Border>(losslessWindow.FindName("RedactWarningPanel")).Visibility);
            }
            finally
            {
                window.Close();
                losslessWindow.Close();
            }
        });
    }

    // V140-267: the plan a window applies carries the source's JPEG block, so the box grows to it.
    [Fact]
    public void Apply_RecordsTheSourcesJpegBlockForRedactBoxes()
    {
        WindowThread.Run(() =>
        {
            using var temp = TestDirectory.Create();
            var path = Path.Combine(temp.Path, "photo.jpg");
            using (var image = ExportEncoderServiceTests.SolidImage(200, 150))
            {
                image.Settings.SetDefine(ImageMagick.MagickFormat.Jpeg, "sampling-factor", "4:2:0");
                image.Write(path, ImageMagick.MagickFormat.Jpeg);
            }

            ImageAnnotationPlan? applied = null;
            var window = new AnnotationsWindow(path, plan => applied = plan);
            var closed = false;
            window.Closed += (_, _) => closed = true;
            try
            {
                WindowThread.Arrange(window);
                var canvas = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("PreviewCanvas"));
                Point At(double x, double y) => new(canvas.ActualWidth * x, canvas.ActualHeight * y);

                window.SelectTool(ImageAnnotationKind.Redact);
                Assert.True(window.PressAt(At(0.30, 0.30)));
                window.MoveTo(At(0.45, 0.45));
                window.ReleaseAt(At(0.45, 0.45));
                Assert.Equal(ImageAnnotationKind.Redact, window.Item(0).Kind);

                Assert.IsType<Button>(window.FindName("ApplyButton"))
                    .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

                Assert.NotNull(applied);
                Assert.True(applied.HasRedaction);
                Assert.Equal(16, applied.RedactBlockSize);
            }
            finally
            {
                if (!closed)
                    window.Close();
            }
        });
    }

    // V140-318: the window shows a photo stored sideways (orientation 6) upright, and its Redact
    // preview grows to the blocks of the file as stored: the stored rows 16..32 of a 40-high file
    // are the upright columns 8..24.
    [Fact]
    public void RedactPreview_OnAJpegTurnedByItsOrientation_GrowsToTheStoredFilesBlocks()
    {
        WindowThread.Run(() =>
        {
            using var temp = TestDirectory.Create();
            var path = Path.Combine(temp.Path, "turned.jpg");
            using (var image = ExportEncoderServiceTests.SolidImage(48, 40))
            {
                var exif = new ImageMagick.ExifProfile();
                exif.SetValue(ImageMagick.ExifTag.Orientation, (ushort)6);
                image.SetProfile(exif);
                image.Orientation = ImageMagick.Orientation.RightTop;
                image.Settings.SetDefine(ImageMagick.MagickFormat.Jpeg, "sampling-factor", "4:2:0");
                image.Write(path, ImageMagick.MagickFormat.Jpeg);
            }

            var window = new AnnotationsWindow(path, _ => { });
            try
            {
                var box = new ImageAnnotationItem(ImageAnnotationKind.Redact, 10, 20, 4, 4, 0, 0, "", 1, "#F38BA8", 4, 28, []);
                Assert.Equal((8, 16, 16, 16), window.RedactAreaOf(box));
            }
            finally
            {
                window.Close();
            }
        });
    }

    // V140-319: annotations follow a resize already in the photo's edits, but not a perspective fix,
    // so only for a photo with one does the window say it draws on the photo before that step.
    [Fact]
    public void UnfollowedEditsNotice_ShowsOnlyWhenThePhotosEditsHoldAPerspectiveFix()
    {
        WindowThread.Run(() =>
        {
            using var temp = TestDirectory.Create();
            var resized = Path.Combine(temp.Path, "resized.png");
            var corrected = Path.Combine(temp.Path, "corrected.png");
            foreach (var path in new[] { resized, corrected })
            {
                using var image = ExportEncoderServiceTests.SolidImage(40, 30);
                image.Write(path, ImageMagick.MagickFormat.Png);
            }

            var edits = new NonDestructiveEditService();
            Assert.True(edits.AppendOperation(resized, "resize", new Dictionary<string, string> { ["width"] = "20", ["height"] = "15" }).Success);
            Assert.True(edits.AppendOperation(corrected, "perspective", new Dictionary<string, string>()).Success);

            var plain = new AnnotationsWindow(resized, _ => { });
            var warned = new AnnotationsWindow(corrected, _ => { });
            try
            {
                Assert.Equal(Visibility.Collapsed, Assert.IsType<Border>(plain.FindName("UnfollowedEditsPanel")).Visibility);
                Assert.Equal(Visibility.Visible, Assert.IsType<Border>(warned.FindName("UnfollowedEditsPanel")).Visibility);
                Assert.Equal(Strings.AnnotationUnfollowedEditsWarning, Assert.IsType<TextBlock>(warned.FindName("UnfollowedEditsText")).Text);
            }
            finally
            {
                plain.Close();
                warned.Close();
            }
        });
    }

    [Fact]
    public void ShouldHandleWindowKey_IgnoresTextEntryFocus()
    {
        WindowThread.Run(() =>
        {
            Assert.False(AnnotationsWindow.ShouldHandleWindowKey(Key.Enter, new TextBox()));
            Assert.False(AnnotationsWindow.ShouldHandleWindowKey(Key.Escape, new RichTextBox()));
            Assert.False(AnnotationsWindow.ShouldHandleWindowKey(Key.A, new Button()));
            Assert.True(AnnotationsWindow.ShouldHandleWindowKey(Key.Enter, new Button()));
            Assert.True(AnnotationsWindow.ShouldHandleWindowKey(Key.Escape, null));
        });
    }

    [Theory]
    [InlineData("#FFFFFF", true)]
    [InlineData("#F9E2AF", true)]
    [InlineData("#000000", false)]
    public void ContrastingTextBrushFor_SelectsReadableNumberLabelBrush(string fill, bool expectBlack)
    {
        var brush = AnnotationsWindow.ContrastingTextBrushFor(fill);

        Assert.Same(expectBlack ? Brushes.Black : Brushes.White, brush);
    }

    [Fact]
    public void Shapes_CanBePlacedWithTwoClicksInsteadOfADrag()
    {
        WindowThread.Run(() =>
        {
            using var temp = TestDirectory.Create();
            var path = Path.Combine(temp.Path, "photo.png");
            using (var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Teal, 400, 300))
                image.Write(path);
            var window = new AnnotationsWindow(path, _ => { });
            try
            {
                WindowThread.Arrange(window);
                var canvas = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("PreviewCanvas"));
                var first = new Point(canvas.ActualWidth * 0.45, canvas.ActualHeight * 0.45);
                var second = new Point(canvas.ActualWidth * 0.55, canvas.ActualHeight * 0.55);
                window.SelectTool(ImageAnnotationKind.Rectangle);

                Assert.True(window.PressAt(first));
                window.ReleaseAt(first);
                Assert.True(window.HasPendingShape);
                Assert.Equal(0, window.ItemCount);
                Assert.Equal(Strings.AnnotationSecondPointStatus, Assert.IsType<TextBlock>(window.FindName("StatusText")).Text);

                Assert.False(window.PressAt(second));
                Assert.False(window.HasPendingShape);
                Assert.Equal(1, window.ItemCount);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void LostMouseCapture_ClearsTransientDragState()
    {
        WindowThread.Run(() =>
        {
            using var temp = TestDirectory.Create();
            var missing = Path.Combine(temp.Path, "missing.png");
            var window = new AnnotationsWindow(missing, _ => throw new InvalidOperationException("Should not apply."));
            try
            {
                SetField(window, "_isDragging", true);
                SetField(window, "_dragStart", new Point(1, 1));
                var points = Assert.IsType<List<ImageAnnotationPoint>>(GetField(window, "_freehandPoints"));
                points.Add(new ImageAnnotationPoint(1, 1));

                InvokePrivate(window, "PreviewCanvas_LostMouseCapture", window.FindName("PreviewCanvas"), null);

                Assert.False(Assert.IsType<bool>(GetField(window, "_isDragging")));
                Assert.Null(GetField(window, "_dragStart"));
                Assert.Empty(points);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void SetField(AnnotationsWindow window, string name, object? value)
        => GetFieldInfo(name).SetValue(window, value);

    private static object? GetField(AnnotationsWindow window, string name)
        => GetFieldInfo(name).GetValue(window);

    private static FieldInfo GetFieldInfo(string name)
        => typeof(AnnotationsWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
           ?? throw new InvalidOperationException($"Field not found: {name}");

    private static void InvokePrivate(AnnotationsWindow window, string name, params object?[] args)
        => (typeof(AnnotationsWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Method not found: {name}"))
            .Invoke(window, args);
}
