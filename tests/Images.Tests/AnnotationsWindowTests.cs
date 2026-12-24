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
