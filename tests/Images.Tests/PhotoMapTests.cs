using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Images.Controls;
using Images.Localization;
using Images.Services;

namespace Images.Tests;

// V40-31: the offline photo map.
[Collection("WpfSmoke")]
public sealed class PhotoMapTests
{
    private const string Eiffel = @"C:\trip\eiffel.jpg";
    private const string Louvre = @"C:\trip\louvre.jpg";
    private const string Shibuya = @"C:\trip\shibuya.jpg";

    // Two photos about 3 km apart in Paris and one in Tokyo.
    private static readonly MapPin[] ParisAndTokyo =
    [
        new(Eiffel, 48.8584, 2.2945),
        new(Louvre, 48.8606, 2.3376),
        new(Shibuya, 35.6595, 139.7005),
    ];

    private static readonly Rect World = new(0, 0, MapProjection.WorldSize, MapProjection.WorldSize);

    [Fact]
    public void Clusters_MergeWhenZoomedOut_SplitWhenZoomedIn_AndHoldEveryPinAtEveryZoom()
    {
        var index = new MapClusterIndex([.. ParisAndTokyo, new MapPin(@"C:\trip\nan.jpg", double.NaN, 2), new MapPin(@"C:\trip\off.jpg", 95, 2)]);

        Assert.Equal(3, index.PinCount);
        var far = index.Within(3, World).OrderByDescending(cluster => cluster.Count).ToList();
        Assert.Equal([2, 1], far.Select(cluster => cluster.Count));
        Assert.Equal([Eiffel, Louvre], index.PathsOf(far[0]));
        Assert.Equal([Shibuya], index.PathsOf(far[1]));

        var near = index.Within(14, World).ToList();
        Assert.Equal(3, near.Count);
        Assert.All(near, cluster => Assert.Equal(1, cluster.Count));

        for (var zoom = MapClusterIndex.MinZoom; zoom <= MapClusterIndex.MaxZoom; zoom++)
        {
            var clusters = index.Within(zoom, World).ToList();
            Assert.Equal(3, clusters.Sum(cluster => cluster.Count));
            Assert.Equal([Eiffel, Louvre, Shibuya], clusters.SelectMany(index.PathsOf).Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public void Shapes_ReadAPolygonFile_AndAMissingOrDamagedFileOnlyLeavesItsLayerOut()
    {
        using var temp = TestDirectory.Create();
        WriteSquareShapefile(Path.Combine(temp.Path, NaturalEarthShapes.LandFile));
        File.WriteAllText(Path.Combine(temp.Path, NaturalEarthShapes.CountriesFile), "not a shape file");

        var shapes = NaturalEarthShapes.Load(temp.Path);

        Assert.True(shapes.IsAvailable);
        Assert.NotNull(shapes.Land);
        Assert.True(shapes.Land.IsFilled);
        Assert.Equal(5, shapes.Land.PointCount);
        var square = Assert.Single(shapes.Land.Shapes);
        var corner = MapProjection.ToWorld(10, 0);
        var opposite = MapProjection.ToWorld(0, 10);
        Assert.Equal(corner.X, square.Bounds.Left, 6);
        Assert.Equal(corner.Y, square.Bounds.Top, 6);
        Assert.Equal(opposite.X, square.Bounds.Right, 6);
        Assert.Equal(opposite.Y, square.Bounds.Bottom, 6);
        Assert.True(square.GeometryFor(1).IsFrozen);
        Assert.False(square.GeometryFor(8).Bounds.IsEmpty);
        Assert.Null(shapes.Countries);
        Assert.Null(shapes.States);
        Assert.False(NaturalEarthShapes.Load(Path.Combine(temp.Path, "missing")).IsAvailable);
    }

    [Fact]
    public void Shapes_TheStagedBundleReadsEveryLayer()
    {
        var folder = NaturalEarthShapes.DefaultFolder;
        Assert.SkipUnless(File.Exists(Path.Combine(folder, NaturalEarthShapes.LandFile)), "The Natural Earth shapes aren't staged; run scripts/Prepare-NaturalEarthBundle.ps1.");

        var shapes = NaturalEarthShapes.Load(folder);

        Assert.All(new[] { shapes.Land, shapes.Countries, shapes.States }, layer =>
        {
            Assert.NotNull(layer);
            Assert.True(layer.PointCount > 10_000, $"Only {layer.PointCount} points.");
        });
    }

    [Fact]
    public void Pane_WithNoShapes_DrawsThePinsOnAPlainBackground_FindsTheDotUnderThePointer_AndPicksIt()
        => WindowThread.Run(() =>
        {
            var pane = NewPane();
            pane.Clusters = new MapClusterIndex(ParisAndTokyo);
            Layout(pane, 800, 600);

            var visible = pane.VisibleClusters();
            Assert.Equal([2, 1], visible.Select(cluster => cluster.Count));
            var (paris, tokyo) = (visible[0], visible[1]);
            var tokyoDot = pane.ToScreen(tokyo.World);
            var pixels = Render(pane);
            Assert.Equal(Colors.Orange, PixelAt(pixels, tokyoDot));
            Assert.Equal(Colors.Navy, PixelAt(pixels, new Point(4, 4)));

            Assert.Equal(tokyo, pane.ClusterAt(tokyoDot));
            Assert.Null(pane.ClusterAt(new Point(4, 4)));

            // A pan redraws in the layout pass that follows it, which is what the timing test times.
            var before = FirstDotX(pane);
            pane.PanBy(new Vector(90, 0));
            pane.Arrange(new Rect(pane.RenderSize));
            Assert.Equal(before - 90, FirstDotX(pane), 3);
            pane.PanBy(new Vector(-90, 0));
            pane.Arrange(new Rect(pane.RenderSize));

            MapCluster? invoked = null;
            pane.ClusterInvoked += (_, e) => invoked = e.Cluster;
            pane.Pick(paris);
            Assert.Equal(paris, pane.SelectedCluster);
            Assert.Equal(paris, invoked);

            // Zooming in keeps the spot under the pointer still and splits the group.
            var parisDot = pane.ToScreen(paris.World);
            pane.ZoomBy(12 - pane.Zoom, parisDot);
            Assert.Equal(12, pane.Zoom);
            Assert.Null(pane.SelectedCluster);
            Assert.Equal(parisDot.X, pane.ToScreen(paris.World).X, 3);
            Assert.Equal(parisDot.Y, pane.ToScreen(paris.World).Y, 3);
            Assert.Equal([1, 1], pane.VisibleClusters().Select(cluster => cluster.Count));
        });

    [Fact]
    public void Window_PinsEveryLocatedPhoto_ListsThePlaces_AndAPickedPlaceFillsTheGallery()
        => WindowThread.Run(async () =>
        {
            (string Name, IReadOnlyList<string> Paths)? shown = null;
            var window = new PhotoMapWindow(
                _ => ParisAndTokyo,
                _ => NaturalEarthShapes.Empty,
                (_, longitude) => longitude < 100 ? "Paris, France" : "Tokyo, Japan",
                (name, paths) =>
                {
                    shown = (name, paths);
                    return Task.CompletedTask;
                });
            try
            {
                await window.LoadAsync();
                Assert.Equal(3, window.Map.Clusters!.PinCount);
                Assert.Equal(Visibility.Collapsed, window.EmptyState.Visibility);
                Assert.Equal(Strings.Format(nameof(Strings.PhotoMapReadyFormat), 3) + " " + Strings.PhotoMapNoShapes, window.StatusText.Text);

                Layout(window.Map, 800, 600);
                window.RefreshPlaces();
                Assert.Equal(["Paris, France", "Tokyo, Japan"], window.Places.Select(place => place.Name));
                Assert.Equal("Paris, France, 2 photos", window.Places[0].AutomationName);
                Assert.Equal("1 photo", window.Places[1].CountText);
                Assert.Equal("2 places in view", window.PlacesSummaryText.Text);

                // Choosing in the list marks the place; Show photos opens it.
                window.PlacesList.SelectedItem = window.Places[0];
                Assert.Equal(window.Places[0].Cluster, window.Map.SelectedCluster);
                Assert.True(window.ShowPhotosButton.IsEnabled);
                Assert.Null(shown);

                // A click on a dot opens it at once.
                window.Map.Pick(window.Places[1].Cluster);
                Assert.Equal("Tokyo, Japan", shown?.Name);
                Assert.Equal([Shibuya], shown?.Paths);
                Assert.Same(window.Places[1], window.PlacesList.SelectedItem);

                await window.ShowPlaceAsync(window.Places[0].Cluster);
                Assert.Equal("Paris, France", shown?.Name);
                Assert.Equal([Eiffel, Louvre], shown?.Paths);
                Assert.Equal(Strings.Format(nameof(Strings.PhotoMapShownFormat), 2, "Paris, France"), window.StatusText.Text);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public void Window_WithNoLocatedPhotos_ShowsTheEmptyState()
        => WindowThread.Run(async () =>
        {
            var window = new PhotoMapWindow(_ => [], _ => NaturalEarthShapes.Empty, (_, _) => null, (_, _) => Task.CompletedTask);
            try
            {
                await window.LoadAsync();
                Assert.Equal(Visibility.Visible, window.EmptyState.Visibility);
                Assert.Equal(0, window.Map.Clusters!.PinCount);
            }
            finally
            {
                window.Close();
            }
        });

    // V140-242: a location written or stripped while the map is open moves or removes its pin,
    // through the catalog update every write and Recovery Center restore makes, and the view stays put.
    [Fact]
    public void Window_FollowsALocationWrittenOrStrippedWhileItIsOpen()
        => WindowThread.Run(async () =>
        {
            using var temp = TestDirectory.Create();
            var paris = CatalogServiceTests.WriteImageWithExif(temp.Path, "paris.jpg");
            var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
            catalog.Rebuild([temp.Path]);
            var window = new PhotoMapWindow(catalog.GetLocatedPhotos, _ => NaturalEarthShapes.Empty, (_, _) => null, (_, _) => Task.CompletedTask);
            try
            {
                await window.LoadAsync();
                Layout(window.Map, 800, 600);
                // A hand-run layout leaves the first fit queued; do it now, then look elsewhere.
                window.Map.FitToPins();
                window.Map.ZoomBy(-3);
                var west = window.Map.Clusters!.Bounds.X;
                Assert.InRange(west, MapProjection.WorldSize * 0.5, MapProjection.WorldSize * 0.52);
                var (zoom, center) = (window.Map.Zoom, window.Map.Center);

                Assert.True(catalog.RefreshLocation(paris, 35.6595, 139.7005));
                await WaitForAsync(() => window.Map.Clusters!.Bounds.X > MapProjection.WorldSize * 0.8);
                Assert.Equal(1, window.Map.Clusters!.PinCount);
                Assert.Equal(zoom, window.Map.Zoom);
                Assert.Equal(center, window.Map.Center);

                Assert.True(catalog.RefreshLocation(paris, null, null));
                await WaitForAsync(() => window.Map.Clusters!.PinCount == 0);
                Assert.Equal(Visibility.Visible, window.EmptyState.Visibility);
                Assert.Equal(Strings.Format(nameof(Strings.PhotoMapReadyFormat), 0) + " " + Strings.PhotoMapNoShapes, window.StatusText.Text);
            }
            finally
            {
                window.Close();
            }
        });

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(deadline.Elapsed < TimeSpan.FromSeconds(10), "The open map did not catch up with the catalog within 10 s.");
            await Task.Delay(50);
        }
    }

    // The acceptance bar: panning 50,000 pins never holds the window's thread for more than 50 ms.
    // Each step times what one pan costs that thread: the move, the layout and drawing pass it
    // triggers, and the hover test the next mouse move runs. The places list refresh that follows
    // a pan counts as a step too. Min of three runs, since other work shares this PC.
    [Fact]
    public void Window_Panning50000Pins_NeverHoldsTheDispatcherFor50Ms()
        => WindowThread.Run(async () =>
        {
            var pins = SyntheticPins(50_000);
            var built = Stopwatch.StartNew();
            _ = new MapClusterIndex(pins);
            built.Stop();

            var window = new PhotoMapWindow(
                _ => pins,
                token => NaturalEarthShapes.Load(NaturalEarthShapes.DefaultFolder, token),
                (latitude, longitude) => PhotoLocation.TryCreate(latitude, longitude)?.Display,
                (_, _) => Task.CompletedTask);
            try
            {
                await window.LoadAsync();
                Layout(window.Map, 1600, 900);
                var runs = Enumerable.Range(0, 3).Select(_ => WorstStep(window)).ToArray();
                var worst = runs.Min();
                var report = $"50,000 pins, shapes {(window.Map.Shapes?.IsAvailable == true ? "staged" : "not staged")}: worst step {worst.TotalMilliseconds:0.0} ms " +
                             $"(runs {string.Join(", ", runs.Select(run => run.TotalMilliseconds.ToString("0.0")))} ms); index built off the window's thread in {built.ElapsedMilliseconds} ms.";
                TestContext.Current.TestOutputHelper?.WriteLine(report);
                Assert.True(worst < TimeSpan.FromMilliseconds(50), report);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public void MapSource_MakesNoNetworkRequest()
    {
        var source = Path.Combine(RepositoryRoot(), "src", "Images");
        var network = new Regex(@"HttpClient|WebClient|WebRequest|HttpRequestMessage|Socket|TcpClient|WebView|https?://(?!schemas\.microsoft\.com/)", RegexOptions.CultureInvariant);
        foreach (var file in new[] { @"Controls\MapPane.cs", @"Services\MapClusterIndex.cs", @"Services\MapProjection.cs", @"Services\NaturalEarthShapes.cs", "PhotoMapWindow.xaml", "PhotoMapWindow.xaml.cs" })
            Assert.DoesNotMatch(network, File.ReadAllText(Path.Combine(source, file)));
    }

    private static TimeSpan WorstStep(PhotoMapWindow window)
    {
        var map = window.Map;
        var size = map.RenderSize;
        var middle = new Point(size.Width / 2, size.Height / 2);
        var worst = TimeSpan.Zero;
        for (var zoom = MapClusterIndex.MinZoom; zoom <= MapClusterIndex.MaxZoom; zoom++)
        {
            map.Zoom = zoom;
            map.Center = MapProjection.ToWorld(48.8566, 2.3522);
            for (var step = 0; step < 16; step++)
            {
                var watch = Stopwatch.StartNew();
                map.PanBy(new Vector(step % 8 < 4 ? 90 : -90, step % 2 == 0 ? 40 : -25));
                map.Arrange(new Rect(size));
                map.ClusterAt(middle);
                watch.Stop();
                worst = watch.Elapsed > worst ? watch.Elapsed : worst;
            }

            var refresh = Stopwatch.StartNew();
            window.RefreshPlaces();
            refresh.Stop();
            worst = refresh.Elapsed > worst ? refresh.Elapsed : worst;
        }

        return worst;
    }

    // Photos bunch up the way a library does: most around a few home towns and trips, some in
    // bursts at the very same spot, the rest scattered.
    private static MapPin[] SyntheticPins(int count)
    {
        (double Latitude, double Longitude)[] towns =
        [
            (48.8566, 2.3522), (51.5072, -0.1276), (40.7128, -74.0060), (35.6762, 139.6503), (-33.8688, 151.2093),
            (37.7749, -122.4194), (52.5200, 13.4050), (41.9028, 12.4964), (-22.9068, -43.1729), (19.4326, -99.1332),
            (1.3521, 103.8198), (27.0803, -82.4543),
        ];
        var random = new Random(4031);
        var pins = new MapPin[count];
        for (var i = 0; i < count; i++)
        {
            var town = towns[random.Next(towns.Length)];
            var roll = random.NextDouble();
            (double Latitude, double Longitude) at = roll switch
            {
                < 0.55 => (town.Latitude + Gaussian(random) * 0.15, town.Longitude + Gaussian(random) * 0.2),
                < 0.75 => (town.Latitude + Gaussian(random) * 2.5, town.Longitude + Gaussian(random) * 3.5),
                < 0.85 => town,
                _ => (random.NextDouble() * 125 - 55, random.NextDouble() * 360 - 180),
            };
            pins[i] = new MapPin($@"C:\library\{i:D5}.jpg", Math.Clamp(at.Latitude, -85, 85), Math.Clamp(at.Longitude, -180, 180));
        }

        return pins;
    }

    private static double Gaussian(Random random)
        => Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

    private static MapPane NewPane()
        => new()
        {
            WaterBrush = new SolidColorBrush(Colors.Navy),
            LandBrush = new SolidColorBrush(Colors.DarkGreen),
            CoastBrush = new SolidColorBrush(Colors.Gray),
            BorderLineBrush = new SolidColorBrush(Colors.Gray),
            PinBrush = new SolidColorBrush(Colors.Orange),
            PinOutlineBrush = new SolidColorBrush(Colors.Black),
            PinTextBrush = new SolidColorBrush(Colors.Black),
            SelectionBrush = new SolidColorBrush(Colors.White),
        };

    private static void Layout(FrameworkElement element, double width, double height)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
    }

    // Where the first dot drawn sits across the pane, read back from what the pane last drew.
    private static double FirstDotX(Visual visual)
    {
        static double? Find(DrawingGroup group)
        {
            foreach (var child in group.Children.OfType<DrawingGroup>())
            {
                if (child.Transform is TranslateTransform move)
                    return move.X;
                if (Find(child) is { } x)
                    return x;
            }

            return null;
        }

        return Find(VisualTreeHelper.GetDrawing(visual)) ?? throw new InvalidOperationException("The pane drew no dot.");
    }

    private static (byte[] Pixels, int Width) Render(FrameworkElement element)
    {
        var width = (int)element.RenderSize.Width;
        var height = (int)element.RenderSize.Height;
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        return (pixels, width);
    }

    private static Color PixelAt((byte[] Pixels, int Width) image, Point point)
    {
        var offset = ((int)point.Y * image.Width + (int)point.X) * 4;
        return Color.FromArgb(image.Pixels[offset + 3], image.Pixels[offset + 2], image.Pixels[offset + 1], image.Pixels[offset]);
    }

    // One polygon record: a 10-degree square from (0, 0) to (10, 10), closed.
    private static void WriteSquareShapefile(string path)
    {
        (double X, double Y)[] ring = [(0, 0), (0, 10), (10, 10), (10, 0), (0, 0)];
        var content = new byte[44 + 4 + ring.Length * 16];
        BinaryPrimitives.WriteInt32LittleEndian(content, 5);
        BinaryPrimitives.WriteInt32LittleEndian(content.AsSpan(36), 1);
        BinaryPrimitives.WriteInt32LittleEndian(content.AsSpan(40), ring.Length);
        for (var i = 0; i < ring.Length; i++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(content.AsSpan(48 + i * 16), ring[i].X);
            BinaryPrimitives.WriteDoubleLittleEndian(content.AsSpan(56 + i * 16), ring[i].Y);
        }

        var header = new byte[100];
        BinaryPrimitives.WriteInt32BigEndian(header, 9994);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(24), (100 + 8 + content.Length) / 2);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(28), 1000);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(32), 5);
        var record = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(record, 1);
        BinaryPrimitives.WriteInt32BigEndian(record.AsSpan(4), content.Length / 2);
        File.WriteAllBytes(path, [.. header, .. record, .. content]);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Images.sln")))
            directory = directory.Parent;

        return directory?.FullName
               ?? throw new DirectoryNotFoundException("Could not locate the Images repository root.");
    }
}
