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

    // A file still in the cloud isn't read for its tile. The path here doesn't exist, so the held
    // check, which opens the file, would fail the tile if it ran. The tile gets a cloud mark that a
    // screen reader announces.
    [Fact]
    public void Refresh_MarksATileOnlineOnly_WithoutReadingTheFile()
    {
        RunOnSta(() =>
        {
            const string cloud = @"C:\photos\still-in-the-cloud.jpg";
            const string alsoCloud = @"C:\photos\still-in-the-cloud-2.jpg";
            using var pretend = CloudFileState.Pretend(cloud, CloudFileState.RecallOnDataAccess);
            using var pretendToo = CloudFileState.Pretend(alsoCloud, CloudFileState.RecallOnDataAccess);
            using var controller = new FolderPreviewController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                loadThumbnail: (_, _) => null);

            // The strip shows from two pictures up.
            controller.Refresh(new[] { cloud, alsoCloud }, currentIndex: 0);
            for (var i = 0; i < 50 && !controller.Items[0].IsOnlineOnly && !controller.Items[0].ThumbnailFailed; i++)
                PumpFor(TimeSpan.FromMilliseconds(100));

            Assert.True(controller.Items[0].IsOnlineOnly);
            Assert.False(controller.Items[0].ThumbnailFailed);
            Assert.False(controller.Items[0].IsHeld);
            Assert.Equal(Images.Localization.Strings.MainPreviewTileOnlineOnlyStatus, controller.Items[0].StatusText);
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

    // V140-268: a gallery tile's stars, color label and reject mark come from the photo's sidecar,
    // read on a worker, and each has words a screen reader can say. Turning marks off clears them.
    [Fact]
    public void EnsureMarks_ReadsStarsLabelAndRejectOnAWorker_AndClearMarksTakesThemOff()
    {
        RunOnSta(() =>
        {
            var uiThread = Environment.CurrentManagedThreadId;
            var readThreads = new System.Collections.Concurrent.ConcurrentBag<int>();
            var thumbnail = CreateThumbnail();
            using var controller = new FolderPreviewController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                loadThumbnail: (_, _) => thumbnail,
                readMarks: path =>
                {
                    readThreads.Add(Environment.CurrentManagedThreadId);
                    return path.EndsWith("rated.jpg", StringComparison.OrdinalIgnoreCase)
                        ? new PhotoFlags(3, "Red", PhotoPick.None)
                        : new PhotoFlags(0, null, PhotoPick.Rejected);
                });

            controller.Refresh(new[] { @"C:\photos\rated.jpg", @"C:\photos\rejected.jpg" }, currentIndex: 0);
            var rated = controller.Items[0];
            var rejected = controller.Items[1];
            controller.EnsureMarks(rated);
            controller.EnsureMarks(rejected);
            for (var i = 0; i < 50 && !(rated.HasMarks && rejected.HasMarks && rated.HasThumbnail); i++)
                PumpFor(TimeSpan.FromMilliseconds(100));

            Assert.Equal(2, readThreads.Count);
            Assert.DoesNotContain(uiThread, readThreads);
            Assert.Equal("\u2605\u2605\u2605", rated.RatingStars);
            Assert.Equal("Rated 3 of 5", rated.RatingAutomationName);
            Assert.Equal("Red", rated.ColorLabel);
            Assert.Equal("Red label", rated.ColorLabelAutomationName);
            Assert.False(rated.IsRejected);
            Assert.Equal("Rated 3 of 5, Red label", rated.GalleryItemStatus);
            Assert.True(rejected.IsRejected);
            Assert.False(rejected.HasRating);
            Assert.False(rejected.HasColorLabel);
            Assert.Equal("Rejected", rejected.GalleryItemStatus);

            controller.ClearMarks();

            Assert.False(rated.HasMarks);
            Assert.False(rejected.HasMarks);
            Assert.Equal("", rated.RatingStars);
            Assert.Equal("", rated.GalleryItemStatus);
        });
    }

    // V140-313: another program rates photos while the gallery shows their marks. A burst of change
    // events reads each tile once more; "photo.xmp" beside photo.cr3 is the RAW's, so photo.jpg's
    // tile isn't read again; and once marks are off, a change reads nothing.
    [Fact]
    public void MarksSourceChanged_ReadsEachTileItBelongsToOnceAfterABurst_AndNothingWhenMarksAreOff()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var raw = temp.WriteFile("photo.cr3");
            var jpeg = temp.WriteFile("photo.jpg");
            var other = temp.WriteFile("other.jpg");
            var stemSidecar = temp.WriteFile("photo.xmp", "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"/>");
            var marks = new System.Collections.Concurrent.ConcurrentDictionary<string, PhotoFlags>(StringComparer.OrdinalIgnoreCase);
            var reads = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var thumbnail = CreateThumbnail();
            using var controller = new FolderPreviewController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                loadThumbnail: (_, _) => thumbnail,
                readMarks: path =>
                {
                    reads.AddOrUpdate(path, 1, (_, count) => count + 1);
                    return marks.GetValueOrDefault(path, PhotoFlags.Empty);
                })
            {
                MarksRereadDelay = TimeSpan.FromMilliseconds(100)
            };
            controller.Refresh([raw, jpeg, other], currentIndex: 0);
            foreach (var item in controller.Items)
                controller.EnsureMarks(item);
            PumpUntil(() => reads.Count == 3);
            int Reads(string path) => reads.GetValueOrDefault(path);

            marks[raw] = new PhotoFlags(5, "Red", PhotoPick.None);
            marks[jpeg] = new PhotoFlags(1, null, PhotoPick.None);
            marks[other] = new PhotoFlags(0, null, PhotoPick.Rejected);
            for (var i = 0; i < 5; i++)
                controller.MarksSourceChanged(stemSidecar);
            for (var i = 0; i < 3; i++)
                controller.MarksSourceChanged(other);
            controller.MarksSourceChanged(other + ".xmp");
            PumpUntil(() => controller.Items[0].HasMarks && controller.Items[2].HasMarks);
            PumpFor(TimeSpan.FromMilliseconds(400));

            Assert.Equal(5, controller.Items[0].Marks.Rating);
            Assert.True(controller.Items[2].IsRejected);
            Assert.False(controller.Items[1].HasMarks);
            Assert.Equal(2, Reads(raw));
            Assert.Equal(1, Reads(jpeg));
            Assert.Equal(2, Reads(other));

            controller.ClearMarks();
            controller.MarksSourceChanged(stemSidecar);
            controller.MarksSourceChanged(other);
            PumpFor(TimeSpan.FromMilliseconds(400));

            Assert.Equal(2, Reads(raw));
            Assert.Equal(2, Reads(other));
            Assert.All(controller.Items, item => Assert.False(item.HasMarks));
        });
    }

    // V140-363: another program rewrites the sidecars of a 10,000-photo folder. The pass looks each one
    // up instead of walking every tile, and the tiles showing marks still read them again. The walk it
    // replaced compares 100 million paths, seconds of CPU; the lookup takes tens of milliseconds, more
    // on a slow core, and the thread clock ticks every 15.6 ms.
    [Fact]
    public void MarksSourceChanged_TenThousandSidecarsOverTenThousandTiles_TakesUnderAQuarterSecondOfUiCpu()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var marks = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var thumbnail = CreateThumbnail();
            using var controller = new FolderPreviewController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                loadThumbnail: (_, _) => thumbnail,
                readMarks: path =>
                {
                    marks.AddOrUpdate(path, 1, (_, count) => count + 1);
                    return new PhotoFlags(3, null, PhotoPick.None);
                })
            {
                MarksRereadDelay = TimeSpan.FromHours(1)
            };
            var photos = Enumerable.Range(0, 10_000).Select(i => Path.Combine(temp.Path, $"IMG_{i:D5}.CR3")).ToArray();
            controller.Refresh(photos, currentIndex: 0);
            controller.EnsureMarks(controller.Items[0]);
            controller.EnsureMarks(controller.Items[^1]);
            PumpUntil(() => marks.Count == 2);

            var before = ThreadCpu();
            foreach (var photo in photos)
                controller.MarksSourceChanged(Path.ChangeExtension(photo, ".xmp"));
            controller.RereadChangedMarks();
            var spent = ThreadCpu() - before;
            PumpUntil(() => marks.Values.All(count => count == 2));

            Assert.True(spent < TimeSpan.FromMilliseconds(250), $"Took {spent.TotalMilliseconds:0} ms of UI-thread CPU.");
            Assert.Equal([photos[0], photos[^1]], marks.Keys.Order(StringComparer.OrdinalIgnoreCase));
        });
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GetThreadTimes(IntPtr thread, out long created, out long exited, out long kernel, out long user);

    private static TimeSpan ThreadCpu()
        => GetThreadTimes(GetCurrentThread(), out _, out _, out var kernel, out var user)
            ? TimeSpan.FromTicks(kernel + user)
            : throw new System.ComponentModel.Win32Exception();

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
    public void UseEditedPicture_PutsTheEditedPictureOnItsTile_AndTheFilesOwnThumbnailOnceTheEditsAreGone()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            string[] files = [temp.WriteFile("a.jpg", "a"), temp.WriteFile("b.jpg", "b")];
            var plain = CreateThumbnail();
            var withEdits = CreateThumbnail();
            BitmapSource? stored = null;
            using var controller = new FolderPreviewController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                loadThumbnail: (_, _) => plain,
                storeThumbnail: (_, picture) =>
                {
                    Volatile.Write(ref stored, picture);
                    return withEdits;
                });
            controller.Refresh(files, currentIndex: 0);
            PumpUntil(() => controller.Items.All(item => item.HasThumbnail));
            var opened = (BitmapSource)CreateThumbnail();

            controller.UseEditedPicture(files[0], opened);
            PumpUntil(() => ReferenceEquals(controller.Items[0].Thumbnail, withEdits));

            Assert.Same(opened, Volatile.Read(ref stored));
            Assert.Same(plain, controller.Items[1].Thumbnail);

            controller.UseEditedPicture(files[0], null);
            PumpUntil(() => ReferenceEquals(controller.Items[0].Thumbnail, plain));
            Assert.Same(plain, controller.Items[0].Thumbnail);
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

    // V140-96: switching a RAW+JPEG pair between its files changes one path; the strip used to rebuild every tile.
    [Fact]
    public void Refresh_WhenOneFileGivesWayToAnother_ReplacesThatTileAndKeepsTheOthers()
    {
        RunOnSta(() =>
        {
            var loads = new System.Collections.Concurrent.ConcurrentBag<string>();
            using var controller = new FolderPreviewController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                loadThumbnail: (path, _) =>
                {
                    loads.Add(Path.GetFileName(path));
                    return CreateThumbnail();
                });
            var notifications = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();

            controller.Refresh([@"C:\photos\a.jpg", @"C:\photos\b.cr2", @"C:\photos\c.jpg"], currentIndex: 1);
            PumpFor(TimeSpan.FromMilliseconds(300));
            var before = controller.Items.ToArray();
            var pictures = before.Select(item => item.Thumbnail).ToArray();
            Assert.All(pictures, Assert.NotNull);
            controller.Items.CollectionChanged += (_, e) => notifications.Add(e.Action);

            controller.Refresh(
                [@"C:\photos\a.jpg", @"C:\photos\b.jpg", @"C:\photos\c.jpg"],
                currentIndex: 1,
                isRawJpegPair: path => path.EndsWith("b.jpg", StringComparison.OrdinalIgnoreCase));
            PumpFor(TimeSpan.FromMilliseconds(300));

            Assert.Equal([System.Collections.Specialized.NotifyCollectionChangedAction.Replace], notifications);
            Assert.Same(before[0], controller.Items[0]);
            Assert.Same(before[2], controller.Items[2]);
            Assert.Same(pictures[0], controller.Items[0].Thumbnail);
            Assert.Same(pictures[2], controller.Items[2].Thumbnail);
            Assert.Equal(@"C:\photos\b.jpg", controller.Items[1].Path);
            Assert.True(controller.Items[1].IsCurrent);
            Assert.True(controller.Items[1].IsRawJpegPair);
            Assert.NotNull(controller.Items[1].Thumbnail);
            Assert.Same(controller.Items[1].Thumbnail, controller.ThumbnailFor(@"C:\photos\b.jpg"));
            Assert.Null(controller.ThumbnailFor(@"C:\photos\b.cr2"));
            Assert.Equal(["a.jpg", "b.cr2", "b.jpg", "c.jpg"], loads.Order(StringComparer.Ordinal));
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
