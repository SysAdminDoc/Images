using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Path = System.IO.Path;
using System.Windows.Threading;
using Images.Controls;
using Images.Services;

namespace Images.Tests;

// The policy is one switch for the whole process, so these tests don't run beside others.
[CollectionDefinition("MotionPolicy", DisableParallelization = true)]
public sealed class MotionPolicyCollection;

[Collection("MotionPolicy")]
public sealed class MotionPolicyTests
{
    [Fact]
    public void ReduceMotion_FollowsWindowsUntilTheUserChooses()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));

        Assert.False(MotionPolicy.Resolve(settings, windowsAnimates: true));
        Assert.True(MotionPolicy.Resolve(settings, windowsAnimates: false));

        settings.SetBool(Keys.AccessibilityReduceMotion, false);
        Assert.False(MotionPolicy.Resolve(settings, windowsAnimates: false));

        settings.SetBool(Keys.AccessibilityReduceMotion, true);
        Assert.True(MotionPolicy.Resolve(settings, windowsAnimates: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryViewerAnimation_JumpsToItsEndStateWhenMotionIsReduced(bool reduce)
    {
        RunOnSta(() =>
        {
            MotionPolicy.Pin(reduce);
            try
            {
                var fading = new Border { Width = 40, Height = 20, Opacity = 0, Visibility = Visibility.Collapsed };
                MotionPolicy.SetFadeInOnShow(fading, new Duration(TimeSpan.FromMilliseconds(280)));
                var pulsing = new Ellipse { Width = 6, Height = 6 };
                var popScale = new ScaleTransform(1, 1);
                var popping = new Ellipse { Width = 6, Height = 6, RenderTransform = popScale };
                var canvas = new ZoomPanImage { Source = Solid(300, 200), Width = 400, Height = 300 };
                // The same binding the theme's menus and drop-downs use.
                var popup = (Popup)XamlReader.Parse(
                    "<Popup xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' " +
                    "xmlns:svc='clr-namespace:Images.Services;assembly=Images' AllowsTransparency='True' " +
                    "PopupAnimation='{Binding Path=(svc:MotionPolicy.PopupAnimation)}' />");
                var root = new StackPanel();
                foreach (var element in new UIElement[] { fading, pulsing, popping, canvas, popup })
                    root.Children.Add(element);

                using var host = new HwndSource(new HwndSourceParameters("motion") { ParentWindow = new IntPtr(-3), WindowStyle = 0 })
                {
                    RootVisual = root,
                };
                root.UpdateLayout();
                root.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);

                fading.Visibility = Visibility.Visible;
                root.UpdateLayout();
                MotionPolicy.SetPulse(pulsing, true);
                MotionPolicy.SetPop(popping, true);
                canvas.Rotation = 90;

                Assert.Equal(!reduce, fading.HasAnimatedProperties);
                Assert.Equal(!reduce, pulsing.HasAnimatedProperties);
                Assert.Equal(!reduce, popScale.HasAnimatedProperties);
                Assert.Equal(!reduce, canvas.IsTurning);
                Assert.Equal(reduce ? PopupAnimation.None : PopupAnimation.Fade, popup.PopupAnimation);
                if (reduce)
                {
                    Assert.Equal(1, fading.Opacity);
                    Assert.Equal(1, pulsing.Opacity);
                    Assert.Equal(1, popScale.ScaleX);
                    Assert.Equal(1, popScale.ScaleY);
                    Assert.Equal(90, canvas.ShownRotation);
                }

                // A change of mind reaches the next menu opened without a restart.
                MotionPolicy.Pin(!reduce);
                root.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Assert.Equal(reduce ? PopupAnimation.Fade : PopupAnimation.None, popup.PopupAnimation);
            }
            finally
            {
                MotionPolicy.Pin(null);
            }
        });
    }

    // V140-379: since V140-244 the details panel is a template, and a transform written in a
    // template comes frozen. The rename status dot's pop threw on it, which stopped a rename before
    // its Undo toast.
    [Fact]
    public void Pop_AnimatesItsOwnCopy_OfAFrozenTemplateTransform()
    {
        RunOnSta(() =>
        {
            MotionPolicy.Pin(false);
            try
            {
                var shared = new ScaleTransform(1, 1);
                shared.Freeze();
                var popping = new Ellipse { Width = 6, Height = 6, RenderTransform = shared };

                MotionPolicy.SetPop(popping, true);

                var own = Assert.IsType<ScaleTransform>(popping.RenderTransform);
                Assert.NotSame(shared, own);
                Assert.True(own.HasAnimatedProperties);
            }
            finally
            {
                MotionPolicy.Pin(null);
            }
        });
    }

    [Fact]
    public void NoAnimationBypassesTheMotionPolicy()
    {
        var source = Path.Combine(RepositoryRoot(), "src", "Images");
        var mainWindow = File.ReadAllText(Path.Combine(source, "MainWindow.xaml"));
        Assert.Contains("a11y:MotionPolicy.FadeInOnShow", mainWindow, StringComparison.Ordinal);
        Assert.Contains("a11y:MotionPolicy.Pulse", mainWindow, StringComparison.Ordinal);
        Assert.Contains("a11y:MotionPolicy.Pop", mainWindow, StringComparison.Ordinal);

        var storyboard = new Regex(@"<Storyboard\b|<BeginStoryboard\b|new Storyboard\b");
        var animationStart = new Regex(@"\.BeginAnimation\((?![^;]*,\s*null\s*\);)");
        var popupAnimation = new Regex(@"PopupAnimation=""(?!\{Binding Path=\(\w+:MotionPolicy\.PopupAnimation\)\}"")");
        var checkedFiles = 0;
        foreach (var path in Directory.EnumerateFiles(source, "*.*", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(path);
            var relative = Path.GetRelativePath(source, path);
            if (!(name.EndsWith(".cs", StringComparison.Ordinal) || name.EndsWith(".xaml", StringComparison.Ordinal)) ||
                relative.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                relative.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                name == "MotionPolicy.cs")
                continue;

            var text = File.ReadAllText(path);
            checkedFiles++;
            Assert.False(storyboard.IsMatch(text), $"{relative} runs a storyboard, which Reduce motion can't stop.");
            Assert.False(animationStart.IsMatch(text), $"{relative} starts an animation without MotionPolicy.Animate.");
            Assert.False(popupAnimation.IsMatch(text), $"{relative} picks a popup animation without MotionPolicy.PopupAnimation.");
            if (name is not ("SettingsViewModel.cs" or "SettingsTransferService.cs"))
                Assert.False(text.Contains("Keys.AccessibilityReduceMotion", StringComparison.Ordinal), $"{relative} reads Reduce motion itself.");
        }

        Assert.True(checkedFiles > 100);
    }

    private static BitmapSource Solid(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)0x80);
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Images.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate the Images repository root.");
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
