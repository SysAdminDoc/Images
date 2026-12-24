using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class ThumbnailCacheTests
{
    // V140-57: a RAW file's preview is turned the way the RAW says when the preview carries no turn
    // of its own, is decoded only as large as the tile needs, and is used only when it covers it.
    [Fact]
    public void RawPreview_IsTurnedUprightAndOnlyUsedWhenItCoversTheTile()
    {
        byte[] jpeg;
        using (var wide = new MagickImage(MagickColors.Gray, 2400, 1600))
            jpeg = wide.ToByteArray(MagickFormat.Jpeg);

        using (var turned = RawEmbeddedPreview.FromJpeg(jpeg, Orientation.RightTop, 256))
        {
            Assert.NotNull(turned);
            Assert.True(turned.Height > turned.Width);
            Assert.InRange(turned.Height, 256u, 1200u);
        }

        using (var upright = RawEmbeddedPreview.FromJpeg(jpeg, Orientation.TopLeft, 256))
            Assert.True(upright!.Width > upright.Height);

        Assert.Null(RawEmbeddedPreview.FromJpeg(jpeg, Orientation.TopLeft, 3000));
    }

    [Fact]
    public void SharedMagickRead_DoesNotBlockSourceDeletion()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "source.png");
        File.WriteAllBytes(path, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="));

        using var stream = MagickSafeReader.OpenSharedRead(path);
        File.Delete(path);

        Assert.False(File.Exists(path));
        Assert.True(stream.CanRead);
    }

    [Fact]
    public void GetOrCreateImageSource_SoftTransparency_KeepsItsAlpha()
    {
        using var temp = TestDirectory.Create();
        CodecRuntime.Configure();
        var source = Path.Combine(temp.Path, "soft.png");
        using (var canvas = new MagickImage(MagickColors.Transparent, 64, 64))
        using (var halfRed = new MagickImage(new MagickColor("#FF000080"), 32, 64))
        {
            canvas.Composite(halfRed, 0, 0, CompositeOperator.Copy);
            canvas.Write(source, MagickFormat.Png);
        }
        var cache = new ThumbnailCache(Path.Combine(temp.Path, "thumbs"), path => MagickSafeReader.Read(path));

        var thumb = Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(
            cache.GetOrCreateImageSource(source, TestContext.Current.CancellationToken));

        Assert.Equal(System.Windows.Media.PixelFormats.Bgra32, thumb.Format);
        var stride = thumb.PixelWidth * 4;
        var pixels = new byte[stride * thumb.PixelHeight];
        thumb.CopyPixels(pixels, stride, 0);
        var soft = 32 * stride + 8 * 4;
        Assert.InRange(pixels[soft + 3], 120, 136);
        Assert.InRange(pixels[soft + 2], 240, 255);
        Assert.InRange(pixels[soft + 1], 0, 12);
        Assert.Equal(0, pixels[32 * stride + 56 * 4 + 3]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GenerateAndCache_Heic_UsesTheWindowsCodecFirst(bool windowsCodecPresent)
    {
        using var temp = TestDirectory.Create();
        var source = temp.WriteFile("photo.heic", "heic bytes");
        var magickReads = 0;
        var cache = new ThumbnailCache(
            Path.Combine(temp.Path, "thumbs"),
            _ =>
            {
                magickReads++;
                return new MagickImage(MagickColors.Blue, 8, 8);
            },
            (_, _) => windowsCodecPresent
                ? System.Windows.Media.Imaging.BitmapSource.Create(4, 4, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, new byte[64], 16)
                : null);

        Assert.NotNull(cache.GenerateAndCache(source, TestContext.Current.CancellationToken));
        Assert.Equal(windowsCodecPresent ? 0 : 1, magickReads);
    }

    [Fact]
    public void GenerateAndCache_DecodesABrokenFileAgainOnlyAfterItChanges()
    {
        using var temp = TestDirectory.Create();
        var source = temp.WriteFile("broken.jpg", "not a picture");
        var reads = 0;
        var cache = new ThumbnailCache(Path.Combine(temp.Path, "thumbs"), path =>
        {
            reads++;
            return MagickSafeReader.Read(path);
        });

        Assert.Null(cache.GenerateAndCache(source));
        Assert.Null(cache.GenerateAndCache(source));
        Assert.Equal(1, reads);

        CodecRuntime.Configure();
        using (var repaired = new MagickImage(MagickColors.Red, 8, 8))
            repaired.Write(source);

        Assert.NotNull(cache.GenerateAndCache(source));
        Assert.Equal(2, reads);
    }

    [Fact]
    public void GenerateAndCache_TriesALockedFileAgain()
    {
        using var temp = TestDirectory.Create();
        var source = temp.WriteFile("locked.jpg");
        var reads = 0;
        var cache = new ThumbnailCache(Path.Combine(temp.Path, "thumbs"), _ =>
        {
            reads++;
            throw new IOException("in use");
        });

        Assert.Null(cache.GenerateAndCache(source));
        Assert.Null(cache.GenerateAndCache(source));

        Assert.Equal(2, reads);
    }

    [Fact]
    public void GetHealth_WhenCacheContainsFiles_ReturnsDisposableCacheTotals()
    {
        using var temp = TestDirectory.Create();
        var partition = Path.Combine(temp.Path, "aa");
        Directory.CreateDirectory(partition);
        File.WriteAllBytes(Path.Combine(partition, "cached.webp"), new byte[1024]);
        File.WriteAllBytes(Path.Combine(partition, "cached.tmp-001.webp"), new byte[512]);
        var cache = new ThumbnailCache(temp.Path, ThumbnailCache.DefaultThumbSize, 4096);

        var health = cache.GetHealth();

        Assert.True(health.IsAvailable);
        Assert.Equal(temp.Path, health.Root);
        Assert.Equal(1024, health.Bytes);
        Assert.Equal(1, health.FileCount);
        Assert.Equal(1, health.TempFileCount);
        Assert.Equal(4096, health.CapBytes);
        Assert.Null(health.Error);
    }

    [Fact]
    public void GetHealth_WhenCacheRootIsMissing_ReturnsAvailableEmptyCache()
    {
        using var temp = TestDirectory.Create();
        var missing = Path.Combine(temp.Path, "thumbs");
        var cache = new ThumbnailCache(missing, ThumbnailCache.DefaultThumbSize, 4096);

        var health = cache.GetHealth();

        Assert.True(health.IsAvailable);
        Assert.Equal(missing, health.Root);
        Assert.Equal(0, health.Bytes);
        Assert.Equal(0, health.FileCount);
        Assert.Equal(0, health.TempFileCount);
    }

    [Fact]
    public void CreateDefault_WhenStorageRootIsUnavailable_ReturnsUnavailableCache()
    {
        var cache = ThumbnailCache.CreateDefault(() => null);

        var health = cache.GetHealth();

        Assert.False(health.IsAvailable);
        Assert.Null(health.Root);
        Assert.Equal(0, health.FileCount);
    }

    [Fact]
    public void CreateDefault_WhenStorageRootExists_ReturnsAvailableCache()
    {
        using var temp = TestDirectory.Create();

        var cache = ThumbnailCache.CreateDefault(() => temp.Path);

        var health = cache.GetHealth();
        Assert.True(health.IsAvailable);
        Assert.Equal(temp.Path, health.Root);
    }

    [Fact]
    public void Clear_WhenCacheContainsThumbnails_DeletesDisposableWebpFilesOnly()
    {
        using var temp = TestDirectory.Create();
        var partition = Path.Combine(temp.Path, "aa");
        Directory.CreateDirectory(partition);
        var cached = Path.Combine(partition, "cached.webp");
        var tempCached = Path.Combine(partition, "cached.tmp-001.webp");
        var ignored = Path.Combine(partition, "notes.txt");
        File.WriteAllBytes(cached, new byte[1024]);
        File.WriteAllBytes(tempCached, new byte[512]);
        File.WriteAllText(ignored, "not cache data");
        var cache = new ThumbnailCache(temp.Path, ThumbnailCache.DefaultThumbSize, 4096);

        var result = cache.Clear();

        Assert.True(result.IsAvailable);
        Assert.Equal(2, result.DeletedCount);
        Assert.Equal(1536, result.DeletedBytes);
        Assert.Equal(0, result.FailedCount);
        Assert.False(File.Exists(cached));
        Assert.False(File.Exists(tempCached));
        Assert.True(File.Exists(ignored));
    }

    [Fact]
    public void Clear_WhenCacheRootIsMissing_ReturnsEmptyAvailableResult()
    {
        using var temp = TestDirectory.Create();
        var missing = Path.Combine(temp.Path, "thumbs");
        var cache = new ThumbnailCache(missing, ThumbnailCache.DefaultThumbSize, 4096);

        var result = cache.Clear();

        Assert.True(result.IsAvailable);
        Assert.Equal(missing, result.Root);
        Assert.Equal(0, result.DeletedCount);
        Assert.Equal(0, result.DeletedBytes);
        Assert.Equal(0, result.FailedCount);
    }

    [Fact]
    public void SnapshotEvictableFiles_SkipsTempAndVanishedFiles()
    {
        using var temp = TestDirectory.Create();
        var cached = Path.Combine(temp.Path, "cached.webp");
        var tempCached = Path.Combine(temp.Path, "cached.tmp-001.webp");
        var vanished = Path.Combine(temp.Path, "vanished.webp");
        File.WriteAllBytes(cached, new byte[1024]);
        File.WriteAllBytes(tempCached, new byte[512]);

        var files = ThumbnailCache.SnapshotEvictableFiles([cached, tempCached, vanished]);

        var file = Assert.Single(files);
        Assert.Equal(cached, file.Path);
        Assert.Equal(1024, file.Length);
    }

    [Fact]
    public void SetAside_EmptiesTheCacheAtOnceAndRestoreSetAsidePutsItBack()
    {
        using var temp = TestDirectory.Create();
        var root = Path.Combine(temp.Path, "thumbs");
        var thumb = WriteThumb(root, "abcdef.webp", "thumb");
        var cache = new ThumbnailCache(root, path => MagickSafeReader.Read(path));

        var setAside = Assert.IsType<ThumbnailCacheSetAside>(cache.SetAside());

        Assert.Equal(1, setAside.FileCount);
        Assert.Equal(5, setAside.Bytes);
        Assert.Equal(0, cache.GetHealth().FileCount);
        Assert.False(File.Exists(thumb));
        Assert.True(Directory.Exists(setAside.SetAsidePath));

        Assert.True(cache.RestoreSetAside(setAside));

        Assert.Equal("thumb", File.ReadAllText(thumb));
        Assert.Equal(1, cache.GetHealth().FileCount);
        Assert.False(Directory.Exists(setAside.SetAsidePath));
    }

    [Fact]
    public void RestoreSetAside_KeepsThumbnailsMadeSinceAndBringsBackTheRest()
    {
        using var temp = TestDirectory.Create();
        var root = Path.Combine(temp.Path, "thumbs");
        var first = WriteThumb(root, "abcdef.webp", "old first");
        var second = WriteThumb(root, "ab1234.webp", "old second");
        var cache = new ThumbnailCache(root, path => MagickSafeReader.Read(path));
        var setAside = Assert.IsType<ThumbnailCacheSetAside>(cache.SetAside());
        WriteThumb(root, "abcdef.webp", "new first");

        Assert.True(cache.RestoreSetAside(setAside));

        Assert.Equal("new first", File.ReadAllText(first));
        Assert.Equal("old second", File.ReadAllText(second));
        Assert.False(Directory.Exists(setAside.SetAsidePath));
    }

    [Fact]
    public void DeleteSetAside_RemovesTheMovedCopyForGood()
    {
        using var temp = TestDirectory.Create();
        var root = Path.Combine(temp.Path, "thumbs");
        WriteThumb(root, "abcdef.webp", "thumb");
        var cache = new ThumbnailCache(root, path => MagickSafeReader.Read(path));
        var setAside = Assert.IsType<ThumbnailCacheSetAside>(cache.SetAside());

        var result = cache.DeleteSetAside(setAside);

        Assert.True(result.IsAvailable);
        Assert.Equal(1, result.DeletedCount);
        Assert.Equal(0, result.FailedCount);
        Assert.False(Directory.Exists(setAside.SetAsidePath));
        Assert.False(cache.RestoreSetAside(setAside));
    }

    [Fact]
    public void SetAside_WithNoCacheFolder_ReturnsNull()
    {
        using var temp = TestDirectory.Create();
        var cache = new ThumbnailCache(Path.Combine(temp.Path, "thumbs"), path => MagickSafeReader.Read(path));

        Assert.Null(cache.SetAside());
    }

    private static string WriteThumb(string root, string name, string content)
    {
        var path = Path.Combine(root, name[..2], name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }
}
