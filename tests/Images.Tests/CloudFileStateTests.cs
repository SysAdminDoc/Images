using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class CloudFileStateTests
{
    // One picture on this PC and one that reads as online only. The second is also held open with
    // no sharing, so anything that tried to read it would fail and show up as a failure. Every
    // scan leaves it alone, counts it and reports no failure; thumbnails, preload and the delete
    // result treat it as a cloud file too.
    [Fact]
    public void BackgroundWork_LeavesAnOnlineOnlyFileInTheCloud_AndCountsIt()
    {
        using var temp = TestDirectory.Create();
        var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var local = Path.Combine(photos, "local.jpg");
        var cloud = Path.Combine(photos, "cloud.jpg");
        using (var image = new MagickImage(MagickColors.Orange, 64, 48))
            image.Write(local);
        using (var image = new MagickImage(MagickColors.Teal, 48, 64))
            image.Write(cloud);

        using var pretend = CloudFileState.Pretend(cloud, FileAttributes.Archive | CloudFileState.RecallOnDataAccess);
        using var locked = new FileStream(cloud, FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.True(CloudFileState.IsOnlineOnly(cloud));
        Assert.False(CloudFileState.IsOnlineOnly(local));

        var duplicates = new DuplicateCleanupService(() => Path.Combine(temp.Path, "quarantine")).Scan([photos]);
        Assert.Equal((1, 0, 1), (duplicates.FileCount, duplicates.FailedCount, duplicates.LeftInCloudCount));

        var health = new FileHealthScanService().Scan([photos]);
        Assert.Equal((0, 1), (health.FailedCount, health.LeftInCloudCount));

        var inbox = new ImportInboxService().BuildInbox([photos], Path.Combine(temp.Path, "library"));
        Assert.Equal((1, 0, 1), (inbox.SourceCount, inbox.FailedCount, inbox.LeftInCloudCount));

        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        var rebuilt = catalog.Rebuild([photos]);
        Assert.Equal((1, 0, 1), (rebuilt.IndexedCount, rebuilt.FailedCount, rebuilt.LeftInCloudCount));

        var faces = FaceReviewService.Analyze([cloud], analyzer: _ => throw new InvalidOperationException("An online-only photo reached the face model."));
        Assert.Equal(1, faces.LeftInCloudCount);

        // No thumbnail is made from the file. The one Windows already holds becomes the tile.
        var cache = new ThumbnailCache(Path.Combine(temp.Path, "thumbs"), 256, 64L * 1024 * 1024)
        {
            CloudThumbnail = (_, _) => null,
        };
        Assert.Null(cache.GenerateAndCache(cloud));
        Assert.Null(cache.GetOrCreateImageSource(cloud));
        Assert.NotNull(cache.GetOrCreateImageSource(local));
        var fromWindows = BitmapSource.Create(8, 8, 96, 96, PixelFormats.Bgr24, null, new byte[8 * 8 * 3], 8 * 3);
        fromWindows.Freeze();
        cache.CloudThumbnail = (_, _) => fromWindows;
        Assert.NotNull(cache.GetOrCreateImageSource(cloud));

        var probed = new ConcurrentBag<string>();
        using var preload = new PreloadService(path =>
        {
            probed.Add(path);
            return PreloadProbeResult.Skip("test probe");
        });
        preload.Enqueue(cloud);
        preload.Enqueue(local);
        Assert.Null(preload.TryGetInFlight(cloud));
        Assert.True(SpinWait.SpinUntil(() => !probed.IsEmpty, TimeSpan.FromSeconds(5)), "The local neighbor was never probed.");
        Assert.Equal(new[] { local }, probed.ToArray());

        var delete = new RecycleBinDeleteService(sendToRecycleBin: _ => null);
        Assert.True(delete.Delete(cloud).WasOnlineOnly);
        Assert.False(delete.Delete(local).WasOnlineOnly);

        Assert.Equal("", CloudFileState.LeftInCloudNote(0));
        Assert.Equal("Done. " + CloudFileState.LeftInCloudNote(3), CloudFileState.WithNote("Done.", 3));
        Assert.Contains("3", CloudFileState.LeftInCloudNote(3));
    }

    // The interop itself, on a file that is on this PC: asking the shell's cache for a thumbnail
    // returns a picture or nothing, and never throws.
    [Fact]
    public void ShellThumbnail_AsksOnlyTheCache()
    {
        using var temp = TestDirectory.Create();
        var photo = Path.Combine(temp.Path, "never-seen-by-explorer.jpg");
        using (var image = new MagickImage(MagickColors.Orange, 64, 48))
            image.Write(photo);

        // Explorer never showed this file, so the cache holds nothing for it, and nothing is extracted.
        Assert.Null(ShellThumbnail.TryGetCached(photo, 256));
        Assert.Null(ShellThumbnail.TryGetCached(Path.Combine(temp.Path, "missing.jpg"), 256));
    }
}
