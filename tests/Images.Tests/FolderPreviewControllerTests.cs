using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ImageMagick;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

public sealed class FolderPreviewControllerTests
{
    [Fact]
    public void Clear_CancelsPendingThumbnailLoadAndKeepsItemsEmpty()
    {
        RunOnSta(() =>
        {
            var thumbnail = CreateThumbnail();
            using var firstStarted = new ManualResetEventSlim();
            using var releaseFirst = new ManualResetEventSlim();
            using var firstFinished = new ManualResetEventSlim();
            var cancellationObserved = 0;

            using var controller = new FolderPreviewController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                loadThumbnail: (path, token) =>
                {
                    if (string.Equals(path, @"C:\photos\first.png", StringComparison.OrdinalIgnoreCase))
                    {
                        firstStarted.Set();
                        releaseFirst.Wait(TimeSpan.FromSeconds(5));
                        if (token.IsCancellationRequested)
                            Interlocked.Exchange(ref cancellationObserved, 1);
                        firstFinished.Set();
                    }

                    return thumbnail;
                });

            controller.Refresh(new[] { @"C:\photos\first.png", @"C:\photos\second.png" }, currentIndex: 0);
            Assert.True(firstStarted.Wait(TimeSpan.FromSeconds(5)));

            controller.Clear();
            releaseFirst.Set();

            Assert.True(firstFinished.Wait(TimeSpan.FromSeconds(5)));
            PumpFor(TimeSpan.FromMilliseconds(100));

            Assert.Equal(1, Volatile.Read(ref cancellationObserved));
            Assert.Empty(controller.Items);
        });
    }

    [Fact]
    public void Refresh_MarksTheTilesOfRawJpegPairs_AndNamesThePairForScreenReaders()
    {
        RunOnSta(() =>
        {
            var thumbnail = CreateThumbnail();
            using var controller = new FolderPreviewController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                loadThumbnail: (_, _) => thumbnail);

            controller.Refresh(
                new[] { @"C:\photos\IMG_1.jpg", @"C:\photos\IMG_2.jpg" },
                currentIndex: 0,
                isRawJpegPair: path => path.EndsWith("IMG_1.jpg", StringComparison.OrdinalIgnoreCase));

            Assert.Equal([true, false], controller.Items.Select(item => item.IsRawJpegPair));
            Assert.Equal("IMG_1.jpg, RAW+JPEG, 1 of 2", controller.Items[0].AccessibleName);
            Assert.Equal("IMG_2.jpg, 2 of 2", controller.Items[1].AccessibleName);
        });
    }

    [Fact]
    public void Refresh_WhenPreviousLoadFinishesLate_IgnoresSupersededThumbnail()
    {
        RunOnSta(() =>
        {
            var thumbnail = CreateThumbnail();
            using var firstStarted = new ManualResetEventSlim();
            using var releaseFirst = new ManualResetEventSlim();
            using var firstFinished = new ManualResetEventSlim();
            var cancellationObserved = 0;

            using var controller = new FolderPreviewController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                loadThumbnail: (path, token) =>
                {
                    if (string.Equals(path, @"C:\photos\old-a.png", StringComparison.OrdinalIgnoreCase))
                    {
                        firstStarted.Set();
                        releaseFirst.Wait(TimeSpan.FromSeconds(5));
                        if (token.IsCancellationRequested)
                            Interlocked.Exchange(ref cancellationObserved, 1);
                        firstFinished.Set();
                    }

                    return thumbnail;
                });

            controller.Refresh(new[] { @"C:\photos\old-a.png", @"C:\photos\old-b.png" }, currentIndex: 0);
            var staleItem = controller.Items[0];
            Assert.True(firstStarted.Wait(TimeSpan.FromSeconds(5)));

            controller.Refresh(new[] { @"C:\photos\new-a.png", @"C:\photos\new-b.png" }, currentIndex: 0);
            releaseFirst.Set();

            Assert.True(firstFinished.Wait(TimeSpan.FromSeconds(5)));
            PumpFor(TimeSpan.FromMilliseconds(100));

            Assert.Equal(1, Volatile.Read(ref cancellationObserved));
            Assert.DoesNotContain(staleItem, controller.Items);
            Assert.False(staleItem.HasThumbnail);
            Assert.All(controller.Items, item => Assert.StartsWith(@"C:\photos\new-", item.Path));
        });
    }

    [Fact]
    public void Refresh_WhenThumbnailLoadFails_TracksFailureAndMarksItem()
    {
        RunOnSta(() =>
        {
            using var controller = new FolderPreviewController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                loadThumbnail: (_, _) => throw new IOException("cache unavailable"));
            var stateChanges = 0;
            var failureChanges = 0;
            controller.StateChanged += (_, _) => stateChanges++;
            controller.ThumbnailFailuresChanged += (_, _) => failureChanges++;

            controller.Refresh(new[] { @"C:\photos\a.png", @"C:\photos\b.png" }, currentIndex: 0);

            PumpUntil(() => controller.ThumbnailFailureCount == 2);

            // A failure changes only the count, so it must not look like a new set of tiles: the
            // gallery would rebuild for each one.
            Assert.Equal(1, stateChanges);
            Assert.Equal(2, failureChanges);
            Assert.Equal(2, controller.ThumbnailFailureCount);
            Assert.Contains("2 folder thumbnails could not be generated", controller.ThumbnailFailureStatusText);
            Assert.All(controller.Items, item => Assert.True(item.ThumbnailFailed));
            Assert.All(controller.Items, item => Assert.False(item.HasThumbnail));
        });
    }

    [Fact]
    public void Refresh_NeverDecodesDocumentsAndShowsTheirType()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            const string pdf = "%PDF-1.4 ";
            const string postScript = "%!PS-Adobe-3.0 EPSF-3.0 ";
            var photo = Path.Combine(temp.Path, "a.jpg");
            CodecRuntime.Configure();
            using (var image = new MagickImage(MagickColors.Red, 8, 8))
                image.Write(photo);
            string[] files =
            [
                photo,
                temp.WriteFile("b.pdf", pdf),
                temp.WriteFile("c.ps", postScript),
                temp.WriteFile("d.eps", postScript),
                temp.WriteFile("e.ai", pdf),
                temp.WriteFile("f.jpg", pdf),
                temp.WriteFile("g.png", "\u0004" + postScript),
                temp.WriteFile("h.cbz", "PK")
            ];
            var decoded = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var cache = new ThumbnailCache(Path.Combine(temp.Path, "thumbs"), path =>
            {
                decoded.Enqueue(path);
                return MagickSafeReader.Read(path);
            });
            using var controller = new FolderPreviewController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                cache.GetOrCreateImageSource,
                cache.StoreRendered);

            controller.Refresh(files, currentIndex: 0);
            PumpUntil(() => controller.Items.All(item => item.HasThumbnail || item.IsHeld || item.ThumbnailFailed), seconds: 60);

            Assert.Equal([photo], decoded);
            Assert.True(controller.Items[0].HasThumbnail);
            Assert.Equal(
                ["PDF", "PS", "EPS", "AI", "PDF", "PS", "CBZ"],
                controller.Items.Skip(1).Select(item => item.HeldType));
            Assert.Equal(0, controller.ThumbnailFailureCount);
            Assert.Equal("PDF, preview appears after you open it", controller.Items[1].StatusText);
            Assert.Equal("", controller.Items[0].StatusText);

            controller.UseOpenedPage(files[1], (BitmapSource)CreateThumbnail());
            PumpUntil(() => controller.Items[1].HasThumbnail, seconds: 60);

            Assert.False(controller.Items[1].IsHeld);
            Assert.NotNull(cache.TryGet(files[1]));
            Assert.Equal([photo], decoded);

            controller.UseOpenedPage(files[^1], (BitmapSource)CreateThumbnail());
            PumpFor(TimeSpan.FromMilliseconds(200));

            Assert.True(controller.Items[^1].IsHeld);
            Assert.Null(cache.TryGet(files[^1]));
        });
    }

    [Fact]
    public void Refresh_WhenAFileCannotBeDecoded_MarksTheTileOnceAndClearsItAfterARetry()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            string[] files = [temp.WriteFile("a.jpg", "broken"), temp.WriteFile("b.jpg", "broken")];
            ImageSource? next = null;
            var requested = 0;
            using var controller = new FolderPreviewController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                loadThumbnail: (_, _) =>
                {
                    Interlocked.Increment(ref requested);
                    return Volatile.Read(ref next);
                });

            controller.Refresh(files, currentIndex: 0);
            PumpUntil(() => controller.ThumbnailFailureCount == 2);
            Assert.All(controller.Items, item => Assert.True(item.ThumbnailFailed));
            Assert.Equal("No preview, this file could not be read", controller.Items[0].StatusText);

            controller.Refresh(files, currentIndex: 1);
            PumpUntil(() => Volatile.Read(ref requested) == 4);
            PumpFor(TimeSpan.FromMilliseconds(50));
            Assert.Equal(2, controller.ThumbnailFailureCount);

            Volatile.Write(ref next, CreateThumbnail());
            controller.Refresh(files, currentIndex: 0);
            PumpUntil(() => controller.Items.All(item => item.HasThumbnail));
            Assert.All(controller.Items, item => Assert.False(item.ThumbnailFailed));
            Assert.False(controller.HasThumbnailFailures);
        });
    }

    [Fact]
    public void UseOpenedPage_WhenTheTileHadFailed_ClearsTheFailure()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            string[] files = [temp.WriteFile("a.pdf", "%PDF-1.4 "), temp.WriteFile("b.jpg", "broken")];
            using var controller = new FolderPreviewController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                loadThumbnail: (_, _) => throw new IOException("locked"),
                storeThumbnail: (_, page) => page);
            controller.Refresh(files, currentIndex: 0);
            PumpUntil(() => controller.ThumbnailFailureCount == 2);

            controller.UseOpenedPage(files[0], (BitmapSource)CreateThumbnail());
            PumpUntil(() => controller.Items[0].HasThumbnail);

            Assert.False(controller.Items[0].ThumbnailFailed);
            Assert.Equal(1, controller.ThumbnailFailureCount);
        });
    }

    [Fact]
    public void Refresh_WithThousandsOfFiles_OnlyRequestsNearbyThumbnails()
    {
        RunOnSta(() =>
        {
            var requested = 0;
            var files = Enumerable
                .Range(1, 5000)
                .Select(i => $@"C:\photos\image{i}.jpg")
                .ToArray();

            using var controller = new FolderPreviewController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                loadThumbnail: (_, _) =>
                {
                    Interlocked.Increment(ref requested);
                    return null;
                });

            controller.Refresh(files, currentIndex: 2500);

            PumpUntil(() => Volatile.Read(ref requested) == 9);

            Assert.Equal(5000, controller.Items.Count);
            Assert.Equal(9, Volatile.Read(ref requested));
        });
    }

    [Fact]
    public void Refresh_WithSameFiles_UpdatesCurrentItemWithoutRebuildingCollection()
    {
        RunOnSta(() =>
        {
            var files = Enumerable
                .Range(1, 1000)
                .Select(i => $@"C:\photos\image{i}.jpg")
                .ToArray();

            using var controller = new FolderPreviewController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                loadThumbnail: (_, _) => null);

            controller.Refresh(files, currentIndex: 10);
            var firstItem = controller.Items[10];

            controller.Refresh(files, currentIndex: 11);

            Assert.Same(firstItem, controller.Items[10]);
            Assert.False(controller.Items[10].IsCurrent);
            Assert.True(controller.Items[11].IsCurrent);
            Assert.Equal(1000, controller.Items.Count);
        });
    }

    [Fact]
    public void Refresh_WithReorderedFiles_RebuildsItemsToMatchSortOrder()
    {
        RunOnSta(() =>
        {
            var files = new List<string>
            {
                @"C:\photos\image1.jpg",
                @"C:\photos\image2.jpg",
                @"C:\photos\image10.jpg"
            };

            using var controller = new FolderPreviewController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                loadThumbnail: (_, _) => null);

            controller.Refresh(files, currentIndex: 2);
            files.Reverse();
            controller.Refresh(files, currentIndex: 0);

            Assert.Equal(files, controller.Items.Select(item => item.Path));
            Assert.True(controller.Items[0].IsCurrent);
        });
    }

    private static ImageSource CreateThumbnail()
    {
        var pixels = new byte[] { 0x21, 0x40, 0x5a, 0xff };
        var bitmap = BitmapSource.Create(
            1,
            1,
            96,
            96,
            PixelFormats.Bgra32,
            palette: null,
            pixels,
            stride: 4);
        bitmap.Freeze();
        return bitmap;
    }

    // Real decodes get longer: the first WebP load alone can take seconds on a busy PC.
    private static void PumpUntil(Func<bool> condition, int seconds = 3)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Timed out while waiting for dispatcher work.");

            PumpFor(TimeSpan.FromMilliseconds(10));
        }
    }

    private static void PumpFor(TimeSpan interval)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = interval
        };

        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };

        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    [Fact]
    public void Refresh_LargeFolder_ReplacesTheListInOneNotification()
    {
        // V140-21: adding tiles one by one raised 20,000 changes, and the strip redid its work for each.
        RunOnSta(() =>
        {
            using var controller = new FolderPreviewController(Dispatcher.CurrentDispatcher, isDisposed: () => true);
            var files = Enumerable.Range(0, 20_000).Select(i => $@"C:\photos\IMG_{i:D5}.jpg").ToArray();
            var notifications = 0;
            controller.Items.CollectionChanged += (_, _) => notifications++;

            controller.Refresh(files, currentIndex: 3);

            Assert.Equal(20_000, controller.Items.Count);
            Assert.Equal(1, notifications);
            Assert.True(controller.Items[3].IsCurrent);
        });
    }

    private static void RunOnSta(Action action)
    {
        Exception? exception = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                exception = ex;
            }
            finally
            {
                WindowThread.EndDispatcher();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (exception is not null)
            ExceptionDispatchInfo.Capture(exception).Throw();
    }
}
