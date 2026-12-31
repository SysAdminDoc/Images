using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class ThumbnailCacheTests
{
    [Fact]
    public void ThumbnailRead_ShrinksAJpegWhileDecoding_AndLeavesOtherFormatsAlone()
    {
        using var temp = TestDirectory.Create();
        var jpegPath = Path.Combine(temp.Path, "photo.jpg");
        var pngPath = Path.Combine(temp.Path, "photo.png");
        var pixels = new byte[4000 * 3000 * 3];
        for (var y = 0; y < 3000; y++)
        for (var x = 0; x < 4000; x++)
        {
            var i = (y * 4000 + x) * 3;
            pixels[i] = (byte)(128 + 100 * Math.Sin(x / 37.0) * Math.Cos(y / 53.0));
            pixels[i + 1] = (byte)(x * 255 / 3999);
            pixels[i + 2] = (byte)(y * 255 / 2999);
        }

        CodecRuntime.Configure();
        using (var source = new MagickImage())
        {
            source.ReadPixels(pixels, new PixelReadSettings(4000, 3000, StorageType.Char, PixelMapping.RGB));
            source.Quality = 92;
            source.Write(jpegPath, MagickFormat.Jpeg);
            source.Write(pngPath, MagickFormat.Png);
        }

        using var hinted = MagickSafeReader.ReadCollection(jpegPath, DecodeHostServer.ThumbnailReadSettings(jpegPath, 0, 256));
        using var full = MagickSafeReader.ReadCollection(jpegPath, new MagickReadSettings { FrameIndex = 0, FrameCount = 1 });
        using var png = MagickSafeReader.ReadCollection(pngPath, DecodeHostServer.ThumbnailReadSettings(pngPath, 0, 256));

        // libjpeg scales by eighths and never below the 512 px asked for.
        Assert.InRange(hinted[0].Width, 512u, 2000u);
        Assert.True(hinted[0].Height >= 512, $"The JPEG decoded {hinted[0].Width} x {hinted[0].Height}.");
        Assert.Equal((4000u, 3000u), (full[0].Width, full[0].Height));
        Assert.Equal((4000u, 3000u), (png[0].Width, png[0].Height));
        // Shrunk to the thumbnail, the hinted and full decodes agree.
        hinted[0].Resize(new MagickGeometry(256, 256) { Greater = true });
        full[0].Resize(new MagickGeometry(256, 256) { Greater = true });
        Assert.Equal((full[0].Width, full[0].Height), (hinted[0].Width, hinted[0].Height));
        using var hintedPixels = hinted[0].GetPixels();
        using var fullPixels = full[0].GetPixels();
        var a = hintedPixels.ToByteArray(PixelMapping.RGB)!;
        var b = fullPixels.ToByteArray(PixelMapping.RGB)!;
        var meanDifference = Enumerable.Range(0, a.Length).Average(i => Math.Abs(a[i] - b[i]));
        Assert.True(meanDifference < 1.5, $"The hinted thumbnail differs from the full decode by {meanDifference:0.00} on average.");
    }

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
    public void APictureWithSavedEdits_GetsAThumbnailThatShowsThem_AndThePlainOneBackOnceTheyAreGone()
    {
        using var temp = TestDirectory.Create();
        CodecRuntime.Configure();
        var source = Path.Combine(temp.Path, "halves.png");
        using (var canvas = new MagickImage(MagickColors.Red, 64, 32))
        using (var right = new MagickImage(MagickColors.Blue, 32, 32))
        {
            canvas.Composite(right, 32, 0, CompositeOperator.Copy);
            canvas.Write(source, MagickFormat.Png);
        }

        var info = new FileInfo(source);
        var decodes = 0;
        var cache = new ThumbnailCache(Path.Combine(temp.Path, "thumbs"), path =>
        {
            decodes++;
            return MagickSafeReader.Read(path);
        });
        var cancel = TestContext.Current.CancellationToken;

        // A picture without edits keeps the name earlier versions cached it under.
        var plainName = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"{source.ToLowerInvariant()}|{info.LastWriteTimeUtc.Ticks}|{info.Length}|upright|exact-alpha"))).ToLowerInvariant();
        Assert.Equal(plainName, Path.GetFileNameWithoutExtension(cache.GetCachePath(source, info.LastWriteTimeUtc.Ticks, info.Length)));
        Assert.Equal("red", LeftHalfOf(cache.GetOrCreateImageSource(source, cancel)));

        var edits = new NonDestructiveEditService();
        Assert.True(edits.AppendOperation(source, "flip-horizontal").Success);

        // V140-141: the tile is drawn with the edits before the picture is ever opened, from one
        // read of the whole picture, and opening it later finds that thumbnail already there.
        Assert.Equal("blue", LeftHalfOf(cache.GetOrCreateImageSource(source, cancel)));
        Assert.Equal(2, decodes);
        var opened = ImageExportService.RenderPreview(
            Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(ImageLoader.Load(source).Image),
            NonDestructiveEditService.GetOperations(edits.LoadSnapshot(source)));
        Assert.Equal("blue", LeftHalfOf(cache.StoreRendered(source, opened)));
        Assert.Equal("blue", LeftHalfOf(cache.GetOrCreateImageSource(source, cancel)));

        // An 8BF filter step is a plug-in, which runs only when someone opens the picture, so that
        // tile keeps the file's own thumbnail instead.
        Assert.True(edits.AppendOperation(source, FilterPluginService.OperationKind, new Dictionary<string, string> { ["path"] = Path.Combine(temp.Path, "missing.8bf") }).Success);
        Assert.Equal("red", LeftHalfOf(cache.GetOrCreateImageSource(source, cancel)));
        Assert.Equal(2, decodes);

        Assert.True(edits.ClearMasterOperations(source).Success);

        Assert.Equal("red", LeftHalfOf(cache.GetOrCreateImageSource(source, cancel)));
        Assert.Equal(2, decodes);
    }

    private static string LeftHalfOf(System.Windows.Media.ImageSource? thumbnail)
    {
        var bitmap = Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(thumbnail);
        var converted = new System.Windows.Media.Imaging.FormatConvertedBitmap(bitmap, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        var pixel = new byte[4];
        converted.CopyPixels(new System.Windows.Int32Rect(bitmap.PixelWidth / 4, bitmap.PixelHeight / 2, 1, 1), pixel, 4, 0);
        return pixel[2] > 200 && pixel[0] < 60 ? "red" : pixel[0] > 200 && pixel[2] < 60 ? "blue" : $"{pixel[2]},{pixel[1]},{pixel[0]}";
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
