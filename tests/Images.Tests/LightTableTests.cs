using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Images.Controls;
using Images.Services;

namespace Images.Tests;

// These tests create the process-wide WPF Application. Created during the parallel phase, it lets
// controls built on other test threads add to its resources at the same time, which corrupted the
// dictionary and failed every window test after it. WpfSmoke runs alone, with the other window tests.
[Collection("WpfSmoke")]
public sealed class LightTableTests
{
    [Fact]
    public void Set_StartsWithFourFromTheOpenPhoto_AndStaysBetweenTwoAndEight()
    {
        var folder = Enumerable.Range(1, 12).Select(i => $@"C:\shoot\IMG_{i:0000}.jpg").ToList();
        folder.Insert(3, @"C:\shoot\comic.cbz");

        var set = new LightTableSet(folder, 1);

        Assert.Equal(new[] { @"C:\shoot\IMG_0002.jpg", @"C:\shoot\IMG_0003.jpg", @"C:\shoot\IMG_0004.jpg", @"C:\shoot\IMG_0005.jpg" }, set.Paths);
        while (set.AddNext())
        {
        }

        Assert.Equal(LightTableSet.MaximumTiles, set.Paths.Count);
        Assert.False(set.CanAdd);
        foreach (var path in set.Paths.Skip(2).ToArray())
            Assert.True(set.Remove(path));
        Assert.False(set.Remove(set.Paths[0]));
        Assert.Equal(LightTableSet.MinimumTiles, set.Paths.Count);
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(3, 2)]
    [InlineData(4, 2)]
    [InlineData(5, 3)]
    [InlineData(6, 3)]
    [InlineData(8, 4)]
    public void ColumnsFor_LaysOutTwoUpToFourByTwo(int count, int columns)
        => Assert.Equal(columns, LightTableSet.ColumnsFor(count));

    [Fact]
    public void Window_LinksZoomAndPanUntilUnlinked()
    {
        RunOnSta(() =>
        {
            var files = new[] { @"C:\shoot\a.jpg", @"C:\shoot\b.jpg", @"C:\shoot\c.jpg" };
            var window = new LightTableWindow(files, 0, _ => MakeBitmap());
            try
            {
                var canvases = window.Canvases;
                Assert.Equal(3, canvases.Count);

                canvases[0].SetViewState(new ZoomPanViewState(2.5, 40, -12));
                Assert.All(canvases, canvas => Assert.Equal(new ZoomPanViewState(2.5, 40, -12), canvas.GetViewState()));

                window.LinkCheckBox.IsChecked = false;
                canvases[1].SetViewState(new ZoomPanViewState(4, 0, 0));
                Assert.Equal(2.5, canvases[0].GetViewState().Scale, precision: 6);

                window.LinkCheckBox.IsChecked = true;
                Assert.All(canvases, canvas => Assert.Equal(2.5, canvas.GetViewState().Scale, precision: 6));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Window_RotationFollowsTheLink_AndATileMenuSavesARating()
    {
        using var temp = TestDirectory.Create();
        var files = new[] { temp.WriteFile("a.jpg"), temp.WriteFile("b.jpg") };
        RunOnSta(() =>
        {
            var window = new LightTableWindow(files, 0, _ => MakeBitmap(), new PhotoFlagService(() => null));
            try
            {
                var menu = window.TileMenu(files[0]);
                Click(menu.Items.OfType<System.Windows.Controls.MenuItem>().Single(item => (string)item.Header == Images.Localization.Strings.LightTableRotateRight));
                Assert.All(window.Canvases, canvas => Assert.Equal(90, canvas.Rotation));

                var rating = menu.Items.OfType<System.Windows.Controls.MenuItem>().Single(item => (string)item.Header == Images.Localization.Strings.LightTableRating);
                var four = Images.Localization.Strings.Format(nameof(Images.Localization.Strings.CommandPalette_RateFormat), 4);
                Click(rating.Items.OfType<System.Windows.Controls.MenuItem>().Single(item => (string)item.Header == four));

                Assert.Equal(4, PhotoFlagSidecar.Read(files[0]).Rating);
                Assert.Equal(PhotoFlagText.Stars(4), window.TileFlagsText(files[0]));
                Assert.Equal("", window.TileFlagsText(files[1]));
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void Click(System.Windows.Controls.MenuItem item)
        => item.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));

    private static BitmapSource MakeBitmap()
    {
        var bitmap = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, new byte[4 * 4 * 4], 16);
        bitmap.Freeze();
        return bitmap;
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var createdApplication = Application.Current is null;
                var application = Application.Current ?? new Application
                {
                    ShutdownMode = ShutdownMode.OnExplicitShutdown
                };

                application.Resources.MergedDictionaries.Clear();
                application.Resources.MergedDictionaries.Add(
                    (ResourceDictionary)Application.LoadComponent(
                        new Uri("/Images;component/Themes/DarkTheme.xaml", UriKind.Relative)));

                action();

                if (createdApplication)
                    application.Shutdown();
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
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
