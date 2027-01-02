using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ImageMagick;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

/// <summary>Where the keyboard goes in the main window, and whether you can see it there.</summary>
[Collection("LocalizationCulture")]
public sealed class KeyboardTraversalTests : IClassFixture<SettingsRestoreFixture>
{
    private static readonly string[] Groups = ["WorkflowRail", "ImageContextBar", "Viewport", "BottomToolbarGrid", "RightSidePanel"];

    [Fact]
    public void Tab_VisitsEachPartOfTheWindowInOrder_AndTheFilmstripOnce()
    {
        RunWithPhotos((window, viewModel, source) =>
        {
            var stops = TabStops(source);

            Assert.Equal(Groups, stops.Select(stop => NamedAncestor(stop, Groups)).Where(name => name is not null).DistinctAdjacent());
            var tile = Assert.Single(stops, stop => NamedAncestor(stop, "FilmstripItems") is not null);
            Assert.Equal("b.png", Photo(tile));

            // The order has to be stated, not left to where the markup happens to sit.
            var groups = Groups.Select(name => Find(window, name)).ToArray();
            Assert.All(groups, group => Assert.Equal(KeyboardNavigationMode.Local, KeyboardNavigation.GetTabNavigation(group)));
            Assert.Equal([1, 2, 3, 4, 5], groups.Select(KeyboardNavigation.GetTabIndex));
        });
    }

    [Fact]
    public void EveryTabStop_HasTheThemesFocusRing()
    {
        RunWithPhotos((window, viewModel, source) =>
        {
            foreach (var expander in Descendants(source.RootVisual).OfType<Expander>().ToArray())
                expander.IsExpanded = true;
            source.RootVisual.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);

            // The system's own ring is a thin dotted line that a dark theme swallows.
            var ring = Application.Current.FindResource("FocusVisual");
            Assert.All(TabStops(source), stop => Assert.Same(ring, ((FrameworkElement)stop).FocusVisualStyle));
        });
    }

    [Theory]
    [InlineData("FilmstripItems")]
    [InlineData("SidePreviewItems")]
    [InlineData("GalleryItems")]
    public void ArrowKeys_WalkTheTiles(string listName)
    {
        RunWithPhotos((window, viewModel, source) =>
        {
            if (listName == "SidePreviewItems")
                viewModel.ToggleFilmstripCommand.Execute(null);
            viewModel.IsGalleryOpen = listName == "GalleryItems";
            source.RootVisual.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);

            var tiles = Descendants(Find(window, listName)).OfType<Button>().ToArray();
            Assert.Equal(["a.png", "b.png", "c.png"], tiles.Select(Photo));
            Assert.Equal([int.MaxValue, 0, int.MaxValue], tiles.Select(tile => tile.TabIndex));

            // Right reaches c.png only while the three tiles share a row. The gallery's tile size is a
            // saved setting, and a size another test left behind wrapped c.png onto a second row (V140-321).
            var list = Find(window, listName);
            Assert.True(
                tiles.Select(tile => Math.Round(tile.TranslatePoint(default, list).Y)).Distinct().Count() == 1,
                $"the tiles don't share a row at tile size {viewModel.GalleryTileSize}");

            Assert.True(tiles[1].Focus());
            Assert.True(Press(source, Key.Right));
            Assert.Equal("c.png", Photo(Keyboard.FocusedElement));

            // Past the last tile the key must not reach the window, which would open the next photo.
            Assert.True(Press(source, Key.Right));
            Assert.Equal("c.png", Photo(Keyboard.FocusedElement));
            Assert.Equal("b.png", Path.GetFileName(viewModel.CurrentPath));
        });
    }

    [Theory]
    [InlineData("FilmstripItems", Key.Right)]
    [InlineData("SidePreviewItems", Key.Right)]
    [InlineData("GalleryItems", Key.Down)]
    public void ArrowKeys_ScrollToTilesOutOfView(string listName, Key key)
    {
        var photos = Enumerable.Range(1, 40).Select(number => $"photo{number:00}.png").ToArray();
        RunWithPhotos((window, viewModel, source) =>
        {
            if (listName == "SidePreviewItems")
                viewModel.ToggleFilmstripCommand.Execute(null);
            viewModel.IsGalleryOpen = listName == "GalleryItems";
            source.RootVisual.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

            Assert.True(Descendants(Find(window, listName)).OfType<Button>().First(tile => Photo(tile) == photos[0]).Focus());
            var visited = new List<string?>();
            while (Photo(Keyboard.FocusedElement) is { } photo && !visited.Contains(photo))
            {
                visited.Add(photo);
                Press(source, key);
            }

            var step = Array.IndexOf(photos, visited[1]);
            Assert.Equal(photos.Where((_, index) => index % step == 0), visited);
            Assert.True(listName == "GalleryItems" ? step > 1 : step == 1);
        }, photos);
    }

    [Fact]
    public void ArrowDown_WalksEveryGalleryRow_WhileThumbnailsFail()
    {
        var photos = Enumerable.Range(1, 40).Select(number => $"photo{number:00}.png").ToArray();
        RunWithPhotos((window, viewModel, source) =>
        {
            viewModel.IsGalleryOpen = true;
            source.RootVisual.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            PumpUntil(() => viewModel.ThumbnailFailureCount > 0);

            // The tiles get the app's sizes here too, so the rows break where they do in the app.
            var gallery = Find(window, "GalleryItems");
            var panel = Descendants(gallery).OfType<Images.Controls.VirtualizingWrapPanel>().Single();
            Assert.Equal(viewModel.GalleryTileStrideHeight, panel.ItemHeight);
            Assert.Equal(viewModel.GalleryTileStrideWidth, panel.ItemWidth);
            var first = Descendants(gallery).OfType<Button>().First(tile => Photo(tile) == photos[0]);
            Assert.Equal(viewModel.GalleryTileSize, first.ActualWidth);

            Assert.True(first.Focus());
            var visited = new List<string?>();
            while (Photo(Keyboard.FocusedElement) is { } photo && !visited.Contains(photo))
            {
                visited.Add(photo);
                Press(source, Key.Down);
                // Failures for the tiles that just came into view land before the next key.
                source.RootVisual.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            }

            var step = Array.IndexOf(photos, visited[1]);
            Assert.True(step > 1, $"Down went from {visited[0]} to {visited[1]}.");
            Assert.Equal(photos.Where((_, index) => index % step == 0), visited);
            Assert.True(viewModel.ThumbnailFailureCount >= visited.Count, $"Only {viewModel.ThumbnailFailureCount} thumbnails failed.");
        }, photos, broken: name => name != photos[0]);
    }

    [Theory]
    [InlineData("FilmstripItems")]
    [InlineData("SidePreviewItems")]
    public void TheStripKeepsTheOpenPhotoInTheMiddle_SoTabLandsOnIt(string listName)
    {
        var photos = Enumerable.Range(1, 40).Select(number => $"photo{number:00}.png").ToArray();
        RunWithPhotos((window, viewModel, source) =>
        {
            if (listName == "SidePreviewItems")
                viewModel.ToggleFilmstripCommand.Execute(null);
            viewModel.OpenFile(Path.Combine(Path.GetDirectoryName(viewModel.CurrentPath)!, photos[19]));
            PumpUntil(() => Path.GetFileName(viewModel.CurrentPath) == photos[19] && viewModel.HasDisplayImage);
            source.RootVisual.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

            var strip = Find(window, listName);
            var tile = Descendants(strip).OfType<Button>().Single(tile => Photo(tile) == photos[19]);
            var center = tile.TranslatePoint(new Point(tile.ActualWidth / 2, 0), strip).X;
            Assert.InRange(center, strip.ActualWidth / 2 - tile.ActualWidth, strip.ActualWidth / 2 + tile.ActualWidth);
            Assert.Equal(photos[19], TabStops(source).Where(stop => NamedAncestor(stop, listName) is not null).Select(Photo).Single());
        }, photos);
    }

    [Fact]
    public void Tab_NeverLandsBehindTheOpenGallery()
    {
        RunWithPhotos((window, viewModel, source) =>
        {
            viewModel.IsGalleryOpen = true;
            source.RootVisual.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);

            var inViewport = TabStops(source).Where(stop => NamedAncestor(stop, "Viewport") is not null).ToArray();

            Assert.NotEmpty(inViewport);
            Assert.All(inViewport, stop => Assert.Equal("GalleryWorkbench", NamedAncestor(stop, "GalleryWorkbench")));
            Assert.Single(inViewport, stop => NamedAncestor(stop, "GalleryItems") is not null);

            var viewport = Find(window, "Viewport");
            Assert.True(Layer("CommandPaletteInput") > Layer("GalleryWorkbench"));
            Assert.True(Layer("ToastHost") > Layer("GalleryWorkbench"));

            int Layer(string name)
            {
                DependencyObject element = Find(window, name);
                while (VisualTreeHelper.GetParent(element) != viewport)
                    element = VisualTreeHelper.GetParent(element);
                return Panel.GetZIndex((UIElement)element);
            }
        });
    }

    [Fact]
    public void Tab_StaysInTheCommandPalette()
    {
        RunWithPhotos((window, viewModel, source) =>
        {
            viewModel.ShowCommandPalette = true;
            source.RootVisual.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
            var input = Find(window, "CommandPaletteInput");
            Assert.True(input.Focus());

            Press(source, Key.Tab);

            Assert.Same(input, Keyboard.FocusedElement);
        });
    }

    [Fact]
    public void ImageArrows_ShowWhileTheyHaveTheKeyboard()
    {
        RunWithPhotos((window, viewModel, source) =>
        {
            SettingsService.Instance.SetBool(Keys.AccessibilityReduceMotion, true);
            try
            {
                var previous = Find(window, "PrevArrow");
                Assert.Equal(0, previous.Opacity);

                Assert.True(previous.Focus());
                Assert.Equal(1, previous.Opacity);

                Assert.True(Find(window, "FitButton").Focus());
                Assert.Equal(0, previous.Opacity);
            }
            finally
            {
                SettingsService.Instance.SetBool(Keys.AccessibilityReduceMotion, false);
            }
        });
    }

    [Fact]
    public void NothingInTheWindowIsAnnouncedByItsTypeName()
    {
        RunWithPhotos((window, viewModel, source) =>
        {
            viewModel.IsGalleryOpen = true;
            source.RootVisual.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);

            var names = Descendants(source.RootVisual).OfType<UIElement>()
                .Select(UIElementAutomationPeer.CreatePeerForElement).Where(peer => peer is not null)
                .SelectMany(peer => (peer.GetChildren() ?? []).Prepend(peer))
                .Select(peer => peer.GetName()).ToArray();

            Assert.Contains("b.png, 2 of 3", names);
            Assert.DoesNotContain(names, name => name.StartsWith("Images.", StringComparison.Ordinal) || name.Contains("ViewModels", StringComparison.Ordinal));
        });
    }

    private static List<DependencyObject> TabStops(HwndSource source)
    {
        var stops = new List<DependencyObject>();
        Assert.True(((UIElement)source.RootVisual).MoveFocus(new TraversalRequest(FocusNavigationDirection.First)));
        while (Keyboard.FocusedElement is DependencyObject stop && !stops.Contains(stop) && stops.Count < 500)
        {
            stops.Add(stop);
            Press(source, Key.Tab);
        }

        return stops;
    }

    /// <summary>Sends a key to whatever has the keyboard and says whether something used it.</summary>
    private static bool Press(HwndSource source, Key key)
    {
        var e = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = Keyboard.KeyDownEvent };
        InputManager.Current.ProcessInput(e);
        source.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        return e.Handled;
    }

    private static string? Photo(object? tile) => ((tile as FrameworkElement)?.DataContext as FolderPreviewItem)?.FileName;

    private static FrameworkElement Find(MainWindow window, string name)
        => Assert.IsAssignableFrom<FrameworkElement>(window.FindName(name));

    private static string? NamedAncestor(DependencyObject element, params string[] names)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is FrameworkElement { Name: var name } && names.Contains(name))
                return name;
        }

        return null;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject element)
        => Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(element))
            .Select(index => VisualTreeHelper.GetChild(element, index))
            .SelectMany(child => Descendants(child).Prepend(child));

    /// <param name="broken">Names written as bytes no decoder reads, so their thumbnails fail.</param>
    private static void RunWithPhotos(Action<MainWindow, MainViewModel, HwndSource> test, string[]? photos = null, Func<string, bool>? broken = null)
    {
        WindowThread.Run(() =>
        {
            using var temp = TestDirectory.Create();
            foreach (var name in photos ?? ["a.png", "b.png", "c.png"])
            {
                if (broken?.Invoke(name) == true)
                {
                    File.WriteAllBytes(Path.Combine(temp.Path, name), Enumerable.Range(0, 512).Select(i => (byte)(i * 31 + 7)).ToArray());
                    continue;
                }

                using var image = new MagickImage(MagickColors.Teal, 8, 8);
                image.Write(Path.Combine(temp.Path, name));
            }

            var window = new MainWindow();
            window.EnsureRightSidePanel();
            try
            {
                var viewModel = Assert.IsType<MainViewModel>(window.DataContext);
                viewModel.OpenFile(Path.Combine(temp.Path, photos?[0] ?? "b.png"));
                PumpUntil(() => viewModel.HasDisplayImage);
                if (!viewModel.IsFilmstripVisible)
                    viewModel.ToggleFilmstripCommand.Execute(null);

                // The keyboard needs a window handle. A message-only one is enough and never shows
                // anything, so the layout moves there instead of opening the window.
                var content = (FrameworkElement)window.Content;
                window.Content = null;
                content.DataContext = viewModel;
                content.Width = 1280;
                content.Height = 840;
                using var source = new HwndSource(new HwndSourceParameters("keyboard") { ParentWindow = new IntPtr(-3), WindowStyle = 0 })
                {
                    RootVisual = content
                };
                content.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);

                test(window, viewModel, source);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void PumpUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Timed out while waiting for dispatcher work.");

            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
    }
}

file static class SequenceExtensions
{
    public static IEnumerable<string?> DistinctAdjacent(this IEnumerable<string?> values)
    {
        string? last = null;
        foreach (var value in values)
        {
            if (value != last)
                yield return value;
            last = value;
        }
    }
}
