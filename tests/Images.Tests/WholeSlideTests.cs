using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using ImageMagick;
using Images.Controls;
using Images.Services;

namespace Images.Tests;

// Tests that read slides start real Images.DecodeHost.exe children and skip unless the OpenSlide
// Lab Pack is staged under src/Images/Codecs/OpenSlide (scripts/Prepare-OpenSlideBundle.ps1).
[Collection("TimingSensitive")]
public sealed class WholeSlideTests
{
    private const string NotStaged = "The OpenSlide Lab Pack isn't staged in this checkout; run scripts\\Prepare-OpenSlideBundle.ps1.";

    [Fact]
    public void Protocol_CarriesASlideRegionRequestAndADescriptionReply()
    {
        var region = new SlideRegion(1_000_000_000_123, 45, 1032, 516, 258, 129);
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            DecodeHostProtocol.WriteRequest(writer, DecodeHostRequest.ForSlideRegion(@"C:\slides\a.svs", region));
            DecodeHostProtocol.WriteRequest(writer, new DecodeHostRequest(@"C:\photos\b.png", 256, 2));
            DecodeHostProtocol.WriteText(writer, "{\"Vendor\":\"aperio\"}");
        }

        stream.Position = 0;
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var slide = DecodeHostProtocol.TryReadRequest(reader)!;
        var picture = DecodeHostProtocol.TryReadRequest(reader)!;
        var reply = DecodeHostProtocol.ReadReply(reader, 1);

        Assert.Equal((DecodeHostRequestKind.SlideRegion, region, 258), (slide.Kind, slide.Region, slide.MaxSize));
        Assert.Equal((DecodeHostRequestKind.Decode, (SlideRegion?)null, 256, 2), (picture.Kind, picture.Region, picture.MaxSize, picture.Frame));
        Assert.Equal("{\"Vendor\":\"aperio\"}", reply.Text);
        Assert.Null(reply.Pixels);
    }

    [Fact]
    public void Pyramid_StartsAtTheCoarsestLevelTheStoredLevelsCanServe()
    {
        var description = new SlideDescription("aperio", 100_000, 80_000,
            [new(100_000, 80_000, 1), new(25_000, 20_000, 4), new(6_250, 5_000, 16)], "4.0.1");

        var pyramid = WholeSlideService.ToPyramid(@"C:\slides\a.svs", description);

        Assert.Equal(17, pyramid.MaxLevel);
        // 4096 pixels of the 1/16 level cover 258 x 2^7 full-size pixels, so level 17 - 7.
        Assert.Equal(10, pyramid.MinLevel);
        Assert.True(pyramid.IsWholeSlide);
        Assert.Equal(11, TileService.ChooseLevel(pyramid, 1000, 800, 1));
        // A view small enough to want level 9 stays on the coarsest level the slide can serve.
        Assert.Equal(pyramid.MinLevel, TileService.ChooseLevel(pyramid, 200, 160, 1));
        var coarsest = TileService.GetSourceRegion(pyramid, new TileKey(pyramid.MinLevel, 0, 0));
        Assert.True(Math.Ceiling(coarsest.Width / 16.0) <= SlideHostReader.MaxReadEdge);
    }

    [Fact]
    public void SourceRegion_AtAHalvedLevel_MapsOntoFullSizePixelsExactly()
    {
        var pyramid = WholeSlideService.ToPyramid("a.tif", new SlideDescription("generic-tiff", 8192, 6144, [new(8192, 6144, 1)], "4.0.1"));

        var full = TileService.GetSourceRegion(pyramid, new TileKey(13, 5, 7));
        var quarter = TileService.GetSourceRegion(pyramid, new TileKey(11, 2, 3));
        var lastColumn = TileService.GetSourceRegion(pyramid, new TileKey(13, 31, 0));

        Assert.Equal(new SlideRegion(1279, 1791, 258, 258, 258, 258), full);
        Assert.Equal(new SlideRegion(511 * 4, 767 * 4, 258 * 4, 258 * 4, 258, 258), quarter);
        Assert.Equal(new SlideRegion(7935, 0, 257, 257, 257, 257), lastColumn);
    }

    // V140-178: with openslide-bin 4.0.1.2 staged (SQLite 3.53.2), a Sakura slide is refused with the
    // reason before the host is asked, other slides still open, and a newer pack's list lifts the hold.
    [Fact]
    public void SakuraSlide_IsHeldUntilThePackCarriesAFixedSqlite()
    {
        using var temp = TestDirectory.Create();
        var newer = Path.Combine(temp.Path, "host");
        Directory.CreateDirectory(Path.GetDirectoryName(OpenSlideLibrary.BundledPath(newer))!);
        File.WriteAllText(
            Path.Combine(Path.GetDirectoryName(OpenSlideLibrary.BundledPath(newer))!, "versions.json"),
            """{ "versions": [ { "id": "openslide", "version": "4.0.2" }, { "id": "sqlite3", "version": "3.54.1-1" } ] }""");
        Assert.Equal(new Version(3, 54, 1), WholeSlideService.BundledSqliteVersion(newer));
        Assert.Null(WholeSlideService.BundledSqliteVersion(Path.Combine(temp.Path, "nothing-staged")));

        using var host = SlideHost.StartOrSkip();
        Assert.True(WholeSlideService.BundledSqliteVersion(host.Pool.HostDirectory) < WholeSlideService.SakuraMinimumSqlite);
        var sakura = SlideTiff.Write(temp.Path, "slide.svslide", 512, 384, [1]);
        var svs = SlideTiff.Write(temp.Path, "slide.svs", 512, 384, [1], SlideTiff.AperioDescription(512, 384));
        var asked = host.LastChild;

        var held = Assert.Throws<InvalidOperationException>(() => WholeSlideService.TryOpen(sakura));
        Assert.Contains("slide.svslide", held.Message, StringComparison.Ordinal);
        Assert.Contains("newer OpenSlide pack", held.Message, StringComparison.Ordinal);
        Assert.Equal(asked, host.LastChild);
        Assert.NotNull(WholeSlideService.TryOpen(svs));
    }

    [Fact]
    public void SettingOff_ListsNoSlides_AndOffersNothingToTheSlideReader()
    {
        using var temp = TestDirectory.Create();
        var tiff = SlideTiff.Write(temp.Path, "tiled.tif", 512, 384, [1]);
        var svs = SlideTiff.Write(temp.Path, "slide.svs", 512, 384, [1], SlideTiff.AperioDescription(512, 384));
        WholeSlideService.Enabled = false;
        var before = WholeSlideService.OpenAttempts;

        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        Assert.False(settings.GetBool(Keys.WholeSlideImages, false));
        Assert.DoesNotContain(".svs", DirectoryNavigator.SupportedExtensions);
        Assert.Null(WholeSlideService.TryOpen(tiff));
        Assert.Null(WholeSlideService.TryOpen(svs));
        var loaded = ImageLoader.Load(tiff);

        Assert.Null(loaded.TilePyramid);
        Assert.DoesNotContain("OpenSlide", loaded.DecoderUsed, StringComparison.Ordinal);
        Assert.Equal(before, WholeSlideService.OpenAttempts);
    }

    [Fact]
    public void SettingOn_ListsSlideFiles_AndOffAgainStopsListingThem()
    {
        try
        {
            WholeSlideService.Enabled = true;
            Assert.All(WholeSlideService.SlideExtensions, extension => Assert.Contains(extension, DirectoryNavigator.SupportedExtensions));
        }
        finally
        {
            WholeSlideService.Enabled = false;
        }

        Assert.All(WholeSlideService.SlideExtensions, extension => Assert.DoesNotContain(extension, DirectoryNavigator.SupportedExtensions));
        Assert.Contains(".tif", DirectoryNavigator.SupportedExtensions);
    }

    [Fact]
    public void ErrorTile_CoversTheTilesPlaceInTheThemesErrorColours()
    {
        var pyramid = WholeSlideService.ToPyramid("a.tif", new SlideDescription("generic-tiff", 8192, 6144, [new(8192, 6144, 1)], "4.0.1"));
        RunOnSta(() =>
        {
            var tile = (Border)ZoomPanImage.CreateErrorTile(pyramid, new TileKey(13, 31, 2));

            Assert.Equal((257d, 258d), (tile.Width, tile.Height));
            Assert.Equal((7935d, 511d), (Canvas.GetLeft(tile), Canvas.GetTop(tile)));
            Assert.NotEqual(DependencyProperty.UnsetValue, tile.ReadLocalValue(Border.BackgroundProperty));
            Assert.NotEqual(DependencyProperty.UnsetValue, tile.ReadLocalValue(Border.BorderBrushProperty));
        });
    }

    [Fact]
    public void TiledTiff_OpensThroughTheChild_AndEachTileIsTheStoredLevel()
    {
        using var host = SlideHost.StartOrSkip();
        using var temp = TestDirectory.Create();
        var path = SlideTiff.Write(temp.Path, "pyramid.tif", 8192, 6144, [1, 4, 16]);

        var opened = WholeSlideService.TryOpen(path);
        var loaded = ImageLoader.Load(path);

        Assert.NotNull(opened);
        var pyramid = opened.Value.Pyramid;
        Assert.Equal(("generic-tiff", 8192, 6144, 13), (pyramid.SlideVendor, pyramid.SourceWidth, pyramid.SourceHeight, pyramid.MaxLevel));
        Assert.Contains("OpenSlide Lab Pack (generic-tiff, 3 stored levels", opened.Value.DecoderUsed, StringComparison.Ordinal);
        Assert.Equal(pyramid, loaded.TilePyramid);
        foreach (var (key, downsample) in new[] { (new TileKey(13, 5, 7), 1), (new TileKey(13, 31, 23), 1), (new TileKey(11, 2, 3), 4), (new TileKey(9, 1, 1), 16) })
        {
            var tile = TileService.LoadTileForDisplay(pyramid, key);
            Assert.False(tile.Failed, tile.Error);
            var bounds = TileService.GetTileBounds(pyramid, key);
            Assert.Equal((bounds.Width, bounds.Height), (tile.Bitmap!.PixelWidth, tile.Bitmap.PixelHeight));
            Assert.Equal(SlideTiff.ExpectedBgra(bounds.X, bounds.Y, bounds.Width, bounds.Height, downsample), CopyPixels(tile.Bitmap));
        }

        // Between stored levels the tile is shrunk from the finer one.
        var between = TileService.LoadTileForDisplay(pyramid, new TileKey(10, 1, 1));
        Assert.Equal((258, 258), (between.Bitmap!.PixelWidth, between.Bitmap.PixelHeight));
    }

    // V140-354: only a picture the decoder turned away for its size goes on to the slide host.
    [Theory]
    [InlineData("MagickResourceLimitErrorException", true)]
    [InlineData("MagickCorruptImageErrorException", false)]
    [InlineData(null, false)]
    public void OnlyAnOverLimitRefusal_MayGoOnToTheSlideHost(string? kind, bool overLimit)
    {
        Assert.Equal(overLimit, new DecodeHostException($"{kind}: no", reason: "no", kind: kind).OverLimit);
        Assert.False(new DecodeHostException("The decoder stopped.", new IOException("pipe")).OverLimit);
    }

    [Fact]
    public void ADamagedTiff_TheDecoderRefuses_NeverReachesTheSlideHost()
    {
        using var host = SlideHost.StartOrSkip();
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "damaged.tif");
        File.WriteAllBytes(path, [(byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, 0xFF, 0xFF, 1, 2, 3, 4, 5, 6, 7, 8]);
        var opens = WholeSlideService.OpenAttempts;
        var requests = 0;
        host.Pool.RequestSent += _ => requests++;

        Assert.ThrowsAny<Exception>(() => ThumbnailCache.ReadFirstFrameInHost(host.Pool, path, 256));
        Assert.Equal(1, requests);
        Assert.ThrowsAny<Exception>(() => ImageLoader.Load(path));
        Assert.Equal(opens, WholeSlideService.OpenAttempts);
    }

    [Fact]
    public void OneTile_ReadsAFractionOfTheSlide()
    {
        using var host = SlideHost.StartOrSkip();
        using var temp = TestDirectory.Create();
        var path = SlideTiff.Write(temp.Path, "big.tif", 16384, 16384, [1, 4, 16]);
        var fileSize = new FileInfo(path).Length;
        var pyramid = WholeSlideService.TryOpen(path)!.Value.Pyramid;
        using var child = Process.GetProcessById(host.LastChild);
        var (readToOpen, _) = IoOf(child);

        var tile = TileService.LoadTileForDisplay(pyramid, new TileKey(pyramid.MaxLevel, 40, 50));
        var (read, peakWorkingSet) = IoOf(child);

        Assert.False(tile.Failed, tile.Error);
        Assert.Equal(child.Id, host.LastChild);
        Assert.True(read - readToOpen < fileSize / 100, $"One tile read {read - readToOpen:N0} bytes of a {fileSize:N0}-byte slide.");
        // The slide decoded whole would be 805 MB of pixels.
        Assert.True(peakWorkingSet < 16384L * 16384 * 3 / 8, $"The child peaked at {peakWorkingSet:N0} bytes.");
    }

    [Fact]
    public void AperioSlide_OpensAsAperio_AndAFileOpenSlideDoesNotKnowFailsWithItsReason()
    {
        using var host = SlideHost.StartOrSkip();
        using var temp = TestDirectory.Create();
        var svs = SlideTiff.Write(temp.Path, "synthetic.svs", 4096, 3072, [1, 4], SlideTiff.AperioDescription(4096, 3072));
        var notASlide = temp.WriteFile("notes.svs", "not a slide");

        var opened = WholeSlideService.TryOpen(svs);
        var loaded = ImageLoader.Load(svs);
        var tile = TileService.LoadTileForDisplay(opened!.Value.Pyramid, new TileKey(opened.Value.Pyramid.MaxLevel, 3, 2));
        var failure = Assert.ThrowsAny<Exception>(() => ImageLoader.Load(notASlide));

        Assert.Equal("aperio", opened.Value.Pyramid.SlideVendor);
        Assert.True(loaded.TilePyramid!.IsWholeSlide);
        Assert.False(tile.Failed, tile.Error);
        Assert.Contains("does not recognize", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A100000PixelSlide_GetsAThumbnailFromItsSmallestStoredLevel()
    {
        using var host = SlideHost.StartOrSkip();
        using var temp = TestDirectory.Create();
        var path = SlideTiff.Write(
            temp.Path, "huge.svs", 100_000, 80_000, [1, 4, 16, 64], SlideTiff.AperioDescription(100_000, 80_000), shareFinerTiles: true);

        using var thumbnail = ThumbnailCache.ReadFirstFrameInHost(host.Pool, path, 256);

        Assert.Equal((256u, 205u), (thumbnail.Width, thumbnail.Height));
        // The smallest stored level, 1,562 x 1,250, shrunk the same way (an area average, which
        // ImageMagick's Scale also is); the grey finer levels were never read.
        using var smallest = new MagickImage();
        smallest.ReadPixels(SlideTiff.ExpectedBgra(0, 0, 1562, 1250, 64), new PixelReadSettings(1562, 1250, StorageType.Char, PixelMapping.BGRA));
        smallest.Scale(new MagickGeometry(256, 205) { IgnoreAspectRatio = true });
        using var expectedPixels = smallest.GetPixels();
        using var actualPixels = thumbnail.GetPixels();
        var expected = expectedPixels.ToByteArray(PixelMapping.BGR)!;
        var actual = actualPixels.ToByteArray(PixelMapping.BGR)!;
        var meanDifference = Enumerable.Range(0, actual.Length).Average(i => Math.Abs(actual[i] - expected[i]));
        Assert.True(meanDifference < 4, $"The thumbnail differs from the smallest level by {meanDifference:0.0} on average.");
    }

    [Fact]
    public void AFitView_ReadsItsTilesThroughSeveralHosts_FasterThanThroughOne()
    {
        using var host = SlideHost.StartOrSkip();
        using var temp = TestDirectory.Create();
        var path = SlideTiff.Write(temp.Path, "big.tif", 16384, 16384, [1, 4, 16]);
        var pyramid = WholeSlideService.TryOpen(path)!.Value.Pyramid;
        // 2,048 px across: 64 tiles, each shrunk by half from the stored 1/4 level.
        var level = pyramid.MaxLevel - 3;
        var (columns, rows) = TileService.GetLevelDimensions(pyramid, level);
        var keys = Enumerable.Range(0, rows).SelectMany(row => Enumerable.Range(0, columns).Select(column => new TileKey(level, column, row))).ToArray();
        using var several = new DecodeHostPool(host.Pool.HostPath, WholeSlideService.SlideTileHosts);
        var children = new ConcurrentDictionary<int, bool>();
        several.RequestSent += id => children[id] = true;

        // The canvas asks for every visible tile at once, each on the thread pool.
        TimeSpan FitView(DecodeHostPool pool)
        {
            WholeSlideService.TilePool = pool;
            var clock = Stopwatch.StartNew();
            var tiles = keys.AsParallel().WithDegreeOfParallelism(8).Select(key => TileService.LoadTileForDisplay(pyramid, key)).ToArray();
            clock.Stop();
            Assert.All(tiles, tile => Assert.False(tile.Failed, tile.Error));
            return clock.Elapsed;
        }

        try
        {
            // Every host opens the slide once before anything is timed.
            FitView(host.Pool);
            FitView(several);
            var one = Math.Min(FitView(host.Pool).TotalMilliseconds, FitView(host.Pool).TotalMilliseconds);
            var spread = Math.Min(FitView(several).TotalMilliseconds, FitView(several).TotalMilliseconds);
            TestContext.Current.TestOutputHelper?.WriteLine($"64 tiles: {one:0} ms through one host, {spread:0} ms through {WholeSlideService.SlideTileHosts}.");

            Assert.Equal(64, keys.Length);
            Assert.True(children.Count >= 2, $"Only {children.Count} host read the tiles.");
            Assert.True(spread <= one * 0.8, $"64 tiles took {one:0} ms through one host and {spread:0} ms through {WholeSlideService.SlideTileHosts}.");
            foreach (var id in children.Keys)
            {
                using var child = Process.GetProcessById(id);
                var (_, peakWorkingSet) = IoOf(child);
                Assert.True(peakWorkingSet < DecodeHostPool.DefaultMemoryLimitBytes / 8, $"A host peaked at {peakWorkingSet:N0} bytes.");
            }
        }
        finally
        {
            WholeSlideService.TilePool = null;
        }
    }

    [Fact]
    public void KilledChild_GivesAnErrorTile_AndTheNextTileComesFromANewChild()
    {
        using var host = SlideHost.StartOrSkip();
        using var temp = TestDirectory.Create();
        var path = SlideTiff.Write(temp.Path, "pyramid.tif", 4096, 4096, [1, 4]);
        var pyramid = WholeSlideService.TryOpen(path)!.Value.Pyramid;
        var children = new List<int>();
        var killNext = false;
        host.Pool.RequestSent += id =>
        {
            children.Add(id);
            if (killNext)
                Process.GetProcessById(id).Kill();
        };

        killNext = true;
        var killed = TileService.LoadTileForDisplay(pyramid, new TileKey(pyramid.MaxLevel, 1, 1));
        killNext = false;
        var next = TileService.LoadTileForDisplay(pyramid, new TileKey(pyramid.MaxLevel, 2, 1));

        Assert.True(killed.Failed);
        Assert.Null(killed.Bitmap);
        Assert.Contains("stopped", killed.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(next.Failed, next.Error);
        Assert.Equal(2, children.Count);
        Assert.NotEqual(children[0], children[1]);
    }

    // One real scan per vendor format from the OpenSlide test data (scripts\Get-SlideFixtures.ps1):
    // it opens as that vendor, and the middle full-size tile the viewer shows is OpenSlide's own read
    // of that stored level 0 region (slidetool), up to rounding in the white composite.
    [Theory]
    [InlineData("CMU-1-Small-Region.svs", "aperio", "ed92d5a9f2e86df67640d6f92ce3e231419ce127131697fbbce42ad5e002c8a7")]
    [InlineData("CMU-1.ndpi", "hamamatsu", "edf4a1ccf395c7000ae93ad3b44c07d97043810e00be0c1d167dd09bbe436e46")]
    [InlineData("CMU-1.vms", "hamamatsu", null)]
    [InlineData("Leica-1.scn", "leica", "63a3c00fef5215497a9725cf19092a93f7f5ff855ce8561af74b087631831a97")]
    [InlineData("CMU-1-Saved-1_16.mrxs", "mirax", null, 0.24, 0.48)]
    [InlineData("OS-2.bif", "ventana", "8c0bcfe258574e1ec5640d280f9c5b664b76840f52b9cdcd321ec690c113dbd2")]
    public void RealSlide_OpensAsItsVendor_AndATileIsOpenSlidesOwnRead(string file, string vendor, string? sha256, double across = 0.5, double down = 0.5)
    {
        using var host = SlideHost.StartOrSkip();
        var path = SlideSamples.PathOrSkip(file, sha256);
        var slidetool = SlideSamples.ToolOrSkip();

        var opened = WholeSlideService.TryOpen(path);

        Assert.NotNull(opened);
        var pyramid = opened.Value.Pyramid;
        Assert.Equal(vendor, pyramid.SlideVendor);
        var (columns, rows) = TileService.GetLevelDimensions(pyramid, pyramid.MaxLevel);
        var key = new TileKey(pyramid.MaxLevel, (int)(columns * across), (int)(rows * down));
        var region = TileService.GetSourceRegion(pyramid, key);
        var tile = TileService.LoadTileForDisplay(pyramid, key);
        Assert.False(tile.Failed, tile.Error);
        Assert.Equal((region.Width, region.Height), ((long)tile.Bitmap!.PixelWidth, (long)tile.Bitmap.PixelHeight));
        var expected = SlideSamples.ReadWithSlidetool(slidetool, path, region);
        var actual = CopyPixels(tile.Bitmap);
        Assert.True(expected.Distinct().Count() > 8, "The tile is blank, so it proves nothing.");
        Assert.Equal(expected.Length, actual.Length);
        var worst = Enumerable.Range(0, actual.Length).Max(i => Math.Abs(actual[i] - expected[i]));
        Assert.True(worst <= 2, $"A channel differs from OpenSlide's read by {worst}.");
    }

    [Fact]
    public void ARealSlide_ListsItsLabelMacroAndThumbnail_AndReadsThemAsOpenSlideDoes()
    {
        using var host = SlideHost.StartOrSkip();
        var path = SlideSamples.PathOrSkip("CMU-1-Small-Region.svs", "ed92d5a9f2e86df67640d6f92ce3e231419ce127131697fbbce42ad5e002c8a7");
        var slidetool = SlideSamples.ToolOrSkip();

        var pyramid = WholeSlideService.TryOpen(path)!.Value.Pyramid;
        var full = WholeSlideService.ReadAssociatedImages(pyramid, maxEdge: 2048);
        var panel = WholeSlideService.ReadAssociatedImages(pyramid);

        Assert.Equal(new[] { "label", "macro", "thumbnail" }, full.Select(image => image.Name));
        Assert.Equal(
            new[] { Images.Localization.Strings.WholeSlideLabelImage, Images.Localization.Strings.WholeSlideMacroImage, Images.Localization.Strings.WholeSlideThumbnailImage },
            full.Select(image => image.Caption));
        // slidetool lists the macro image as 1280 x 431.
        Assert.Equal((1280, 431), (full[1].Image.PixelWidth, full[1].Image.PixelHeight));
        var expected = SlideSamples.ReadAssociatedWithSlidetool(slidetool, path, "macro");
        var actual = CopyPixels(full[1].Image);
        Assert.Equal(expected.Length, actual.Length);
        var worst = Enumerable.Range(0, actual.Length).Max(i => Math.Abs(actual[i] - expected[i]));
        Assert.True(worst <= 2, $"A channel differs from OpenSlide's read by {worst}.");
        Assert.Equal((640, 216), (panel[1].Image.PixelWidth, panel[1].Image.PixelHeight));
    }

    [Fact]
    public void ASlideWithAnIccProfile_IsConvertedInTheHost_OnlyWithColorManagementOn()
    {
        using var host = SlideHost.StartOrSkip();
        using var temp = TestDirectory.Create();
        var profile = ColorProfiles.AdobeRGB1998.ToByteArray();
        var svs = SlideTiff.Write(temp.Path, "adobe.svs", 1024, 768, [1, 4], SlideTiff.AperioDescription(1024, 768), iccProfile: profile);
        var managedBefore = ImageLoader.ColorManagedDisplay;
        try
        {
            ImageLoader.ColorManagedDisplay = false;
            var plainSlide = WholeSlideService.TryOpen(svs)!.Value;
            var key = new TileKey(plainSlide.Pyramid.MaxLevel, 1, 1);
            var region = TileService.GetSourceRegion(plainSlide.Pyramid, key);
            var plain = CopyPixels(TileService.LoadTileForDisplay(plainSlide.Pyramid, key).Bitmap!);
            ImageLoader.ColorManagedDisplay = true;
            var managedSlide = WholeSlideService.TryOpen(svs)!.Value;
            var managed = CopyPixels(TileService.LoadTileForDisplay(managedSlide.Pyramid, key).Bitmap!);

            var stored = SlideTiff.ExpectedBgra((int)region.X, (int)region.Y, (int)region.Width, (int)region.Height, 1);
            Assert.Equal(stored, plain);
            Assert.DoesNotContain("color-managed", plainSlide.DecoderUsed);
            // The tile goes to the display's profile: the monitor's on a legacy SDR monitor, else sRGB.
            var display = DisplayColorService.Current;
            var target = display.UseLegacyMonitorProfile ? new ColorProfile(display.ProfileData!) : ColorProfiles.SRGB;
            Assert.Contains($"color-managed → {display.DestinationLabel}", managedSlide.DecoderUsed);
            using var reference = new MagickImage();
            reference.ReadPixels(stored, new PixelReadSettings((uint)region.Width, (uint)region.Height, StorageType.Char, PixelMapping.BGRA));
            reference.TransformColorSpace(new ColorProfile(profile), target);
            using var referencePixels = reference.GetPixels();
            var expected = referencePixels.ToByteArray(PixelMapping.BGRA)!;
            Assert.NotEqual(stored, expected);
            var worst = Enumerable.Range(0, managed.Length).Max(i => Math.Abs(managed[i] - expected[i]));
            Assert.True(worst <= 1, $"A channel differs from the conversion to the display's profile by {worst}.");
        }
        finally
        {
            ImageLoader.ColorManagedDisplay = managedBefore;
        }
    }

    [Fact]
    public void AScanOpenSlideCantRead_SaysSoByName()
    {
        // OpenSlide 4.0.1 reads brightfield Leica SCN only; this fluorescence scan fails in slidetool too.
        using var host = SlideHost.StartOrSkip();
        var path = SlideSamples.PathOrSkip("Leica-Fluorescence-1.scn", "a9037f7d683dc0a95e2e5f33bceee71f0449042e70e6d1421ca580bcd97a023a");

        var error = Assert.Throws<InvalidDataException>(() => WholeSlideService.TryOpen(path));

        Assert.Contains("'Leica-Fluorescence-1.scn'", error.Message);
        Assert.Contains("Can't find main image", error.Message);
        Assert.DoesNotContain("Exception", error.Message);
    }

    private static byte[] CopyPixels(System.Windows.Media.Imaging.BitmapSource bitmap)
    {
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return pixels;
    }

    private static void RunOnSta(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ex; }
            finally { WindowThread.EndDispatcher(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static (long ReadBytes, long PeakWorkingSet) IoOf(Process process)
    {
        if (!GetProcessIoCounters(process.Handle, out var counters))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        process.Refresh();
        return ((long)counters.ReadTransferCount, process.PeakWorkingSet64);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [Fact]
    public void DicomSeries_OpensAsOneSlideFromAnyOfItsFiles_AndOtherDicomIsLeftAlone()
    {
        using var host = SlideHost.StartOrSkip();
        using var temp = TestDirectory.Create();
        var (level0, level1) = SlideDicom.WriteSeries(temp.Path, "scan", "1.2.826.0.1.3680043.10.999.1", 96, 64);
        var plain = SlideDicom.WritePlain(temp.Path, "xray.dcm");
        var before = WholeSlideService.OpenAttempts;

        var opened = WholeSlideService.TryOpen(level1);
        var loaded = ImageLoader.Load(level0);
        var whole = host.Pool.ReadSlideRegion(level1, new SlideRegion(0, 0, 96, 64, 96, 64));
        var thumbnail = WholeSlideService.TryReadThumbnail(host.Pool, level1, 48);

        Assert.NotNull(opened);
        var pyramid = opened.Value.Pyramid;
        Assert.Equal(("dicom", 96, 64), (pyramid.SlideVendor, pyramid.SourceWidth, pyramid.SourceHeight));
        Assert.Contains("OpenSlide Lab Pack (dicom, 2 stored levels", opened.Value.DecoderUsed, StringComparison.Ordinal);
        Assert.Equal(("dicom", 96, 64), (loaded.TilePyramid?.SlideVendor, loaded.TilePyramid?.SourceWidth, loaded.TilePyramid?.SourceHeight));
        Assert.Equal(SlideDicom.ExpectedBgra(96, 64, 1), whole.Bgra);
        Assert.Equal((48, 32), (thumbnail?.Width, thumbnail?.Height));
        // Another kind of DICOM never reaches the slide reader.
        Assert.Null(WholeSlideService.TryOpen(plain));
        Assert.Null(WholeSlideService.TryReadThumbnail(host.Pool, plain, 48));
        Assert.Equal(before + 2, WholeSlideService.OpenAttempts);
    }

    [Fact]
    public void Folder_ListsADicomSlideOnce_AndOpensItFromAFileThatIsNotListed()
    {
        using var temp = TestDirectory.Create();
        var (first0, first1) = SlideDicom.WriteSeries(temp.Path, "a", "1.2.826.0.1.3680043.10.999.1", 96, 64);
        var (second0, _) = SlideDicom.WriteSeries(temp.Path, "b", "1.2.826.0.1.3680043.10.999.2", 64, 64);
        var plain = SlideDicom.WritePlain(temp.Path, "c-xray.dcm");
        using var navigator = new DirectoryNavigator();
        try
        {
            WholeSlideService.Enabled = true;

            Assert.True(navigator.Open(first1));

            Assert.Equal([first0, second0, plain], navigator.Files);
            Assert.Equal(first0, navigator.CurrentPath);
        }
        finally
        {
            WholeSlideService.Enabled = false;
        }

        // With the setting off every file is listed, as before.
        navigator.Refresh();
        Assert.Equal(5, navigator.Count);
    }

    /// <summary>The Lab Pack turned on against a decode host built beside this test project.</summary>
    private sealed class SlideHost : IDisposable
    {
        private SlideHost(DecodeHostPool pool)
        {
            Pool = pool;
            Pool.RequestSent += id => LastChild = id;
            WholeSlideService.Pool = pool;
            WholeSlideService.Enabled = true;
        }

        public DecodeHostPool Pool { get; }

        public int LastChild { get; private set; }

        public static SlideHost StartOrSkip()
        {
            var pool = new DecodeHostPool(DecodeHostPath(), maxHosts: 1);
            if (!WholeSlideService.IsStaged(pool))
            {
                pool.Dispose();
                Assert.Skip(NotStaged);
            }

            return new SlideHost(pool);
        }

        public void Dispose()
        {
            WholeSlideService.Enabled = false;
            WholeSlideService.Pool = null;
            Pool.Dispose();
        }

        private static string DecodeHostPath()
        {
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Release";
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Images.sln")))
                directory = directory.Parent;

            var path = Path.Combine(
                directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate the Images repository root."),
                "src", "Images.DecodeHost", "bin", configuration, "net10.0-windows10.0.22621.0", DecodeHostPool.HostFileName);
            return File.Exists(path) ? path : throw new FileNotFoundException("The decode host was not built.", path);
        }
    }
}

/// <summary>
/// Writes a tiled, pyramidal, Deflate-compressed RGB TIFF tile by tile, so a large slide costs the
/// test almost no memory, with pixels computed from their full-size position so every stored level
/// can be checked exactly. An Aperio description makes OpenSlide read it as an SVS.
/// </summary>
internal static class SlideTiff
{
    public const int TileEdge = 256;

    public static string AperioDescription(int width, int height)
        => $"Aperio Image Library v12.0.15 \r\n{width}x{height} [0,0 {width}x{height}] ({TileEdge}x{TileEdge}) RAW|AppMag = 20|MPP = 0.4990|Filename = synthetic";

    /// <summary>One pixel of the level with <paramref name="downsample"/>, at that level's coordinates.</summary>
    public static (byte R, byte G, byte B) Pixel(long x, long y, int downsample)
    {
        var fullX = x * downsample;
        var fullY = y * downsample;
        return ((byte)((fullX >> 4) & 255), (byte)((fullY >> 4) & 255), (byte)(((fullX >> 10) * 37 + (fullY >> 10) * 91) & 255));
    }

    public static byte[] ExpectedBgra(int x, int y, int width, int height, int downsample)
    {
        var pixels = new byte[width * height * 4];
        for (var row = 0; row < height; row++)
        for (var column = 0; column < width; column++)
        {
            var (r, g, b) = Pixel(x + column, y + row, downsample);
            var i = (row * width + column) * 4;
            (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (b, g, r, 255);
        }

        return pixels;
    }

    /// <param name="shareFinerTiles">
    /// Compute only the coarsest level; every tile of the finer levels points at one grey tile, so a
    /// slide of any size is quick to write.
    /// </param>
    public static string Write(string directory, string name, int width, int height, int[] downsamples, string? description = null, bool shareFinerTiles = false, byte[]? iccProfile = null)
    {
        var path = Path.Combine(directory, name);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite);
        using var output = new BinaryWriter(file);
        output.Write("II"u8);
        output.Write((ushort)42);
        output.Write(0u);

        var levels = new List<(int Width, int Height, uint[] Offsets, uint[] Counts)>();
        foreach (var downsample in downsamples)
        {
            var levelWidth = width / downsample;
            var levelHeight = height / downsample;
            var columns = (levelWidth + TileEdge - 1) / TileEdge;
            var rows = (levelHeight + TileEdge - 1) / TileEdge;
            var offsets = new uint[columns * rows];
            var counts = new uint[columns * rows];
            var raw = new byte[TileEdge * TileEdge * 3];
            if (shareFinerTiles && downsample != downsamples.Max())
            {
                Array.Fill(raw, (byte)128);
                using var grey = new MemoryStream();
                using (var zlib = new ZLibStream(grey, CompressionLevel.Fastest, leaveOpen: true))
                    zlib.Write(raw);
                Array.Fill(offsets, (uint)file.Position);
                Array.Fill(counts, (uint)grey.Length);
                grey.Position = 0;
                grey.CopyTo(file);
                levels.Add((levelWidth, levelHeight, offsets, counts));
                continue;
            }

            for (var row = 0; row < rows; row++)
            for (var column = 0; column < columns; column++)
            {
                for (var y = 0; y < TileEdge; y++)
                for (var x = 0; x < TileEdge; x++)
                {
                    var (r, g, b) = Pixel(column * TileEdge + x, row * TileEdge + y, downsample);
                    var i = (y * TileEdge + x) * 3;
                    (raw[i], raw[i + 1], raw[i + 2]) = (r, g, b);
                }

                using var compressed = new MemoryStream();
                using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
                    zlib.Write(raw);
                offsets[row * columns + column] = (uint)file.Position;
                counts[row * columns + column] = (uint)compressed.Length;
                compressed.Position = 0;
                compressed.CopyTo(file);
            }

            levels.Add((levelWidth, levelHeight, offsets, counts));
        }

        var nextOffsetPosition = 4L;
        for (var level = 0; level < levels.Count; level++)
        {
            var (levelWidth, levelHeight, offsets, counts) = levels[level];
            Align(file);
            var bitsPosition = file.Position;
            output.Write((ushort)8); output.Write((ushort)8); output.Write((ushort)8);
            var offsetsPosition = WriteLongs(output, offsets);
            var countsPosition = WriteLongs(output, counts);
            long descriptionPosition = 0;
            var descriptionBytes = level == 0 && description is not null ? Encoding.ASCII.GetBytes(description + "\0") : null;
            if (descriptionBytes is not null)
            {
                descriptionPosition = file.Position;
                output.Write(descriptionBytes);
            }

            long iccPosition = 0;
            var iccBytes = level == 0 ? iccProfile : null;
            if (iccBytes is not null)
            {
                Align(file);
                iccPosition = file.Position;
                output.Write(iccBytes);
            }

            Align(file);
            var ifd = file.Position;
            var entries = new List<(ushort Tag, ushort Type, uint Count, uint Value)>
            {
                (254, 4, 1, level == 0 ? 0u : 1u),
                (256, 4, 1, (uint)levelWidth),
                (257, 4, 1, (uint)levelHeight),
                (258, 3, 3, (uint)bitsPosition),
                (259, 3, 1, 8),
                (262, 3, 1, 2),
            };
            if (descriptionBytes is not null)
                entries.Add((270, 2, (uint)descriptionBytes.Length, (uint)descriptionPosition));
            entries.AddRange(
            [
                (277, 3, 1, 3),
                (284, 3, 1, 1),
                (322, 4, 1, TileEdge),
                (323, 4, 1, TileEdge),
                (324, 4, (uint)offsets.Length, offsets.Length == 1 ? offsets[0] : (uint)offsetsPosition),
                (325, 4, (uint)counts.Length, counts.Length == 1 ? counts[0] : (uint)countsPosition),
            ]);
            if (iccBytes is not null)
                entries.Add((34675, 7, (uint)iccBytes.Length, (uint)iccPosition));

            output.Write((ushort)entries.Count);
            foreach (var (tag, type, count, value) in entries)
            {
                output.Write(tag);
                output.Write(type);
                output.Write(count);
                output.Write(value);
            }

            var nextPosition = file.Position;
            output.Write(0u);
            file.Position = nextOffsetPosition;
            output.Write((uint)ifd);
            file.Position = file.Length;
            nextOffsetPosition = nextPosition;
        }

        return path;
    }

    private static long WriteLongs(BinaryWriter output, uint[] values)
    {
        var position = output.BaseStream.Position;
        var bytes = new byte[values.Length * 4];
        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), values[i]);
        output.Write(bytes);
        return position;
    }

    private static void Align(Stream stream)
    {
        if ((stream.Position & 1) != 0)
            stream.WriteByte(0);
    }
}

/// <summary>
/// Writes an uncompressed DICOM whole-slide series the way a scanner export lays it out: one file
/// per zoom level, every tile stored, with a referenced-image sequence ahead of the series number.
/// </summary>
internal static class SlideDicom
{
    private const int TileEdge = 32;
    private const string WholeSlideClass = "1.2.840.10008.5.1.4.1.1.77.1.6";

    public static (string Level0, string Level1) WriteSeries(string directory, string stem, string series, int width, int height)
        => (WriteLevel(Path.Combine(directory, stem + "-1.dcm"), series, series + ".1", @"ORIGINAL\PRIMARY\VOLUME\NONE", width, height, 1),
            WriteLevel(Path.Combine(directory, stem + "-2.dcm"), series, series + ".2", @"DERIVED\PRIMARY\VOLUME\RESAMPLED", width / 2, height / 2, 2));

    /// <summary>The header of another kind of DICOM image (computed radiography), with no pixels.</summary>
    public static string WritePlain(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        using var output = new BinaryWriter(File.Create(path));
        WriteFileMeta(output, "1.2.840.10008.5.1.4.1.1.1", "1.2.826.0.1.3680043.10.999.9");
        return path;
    }

    public static (byte R, byte G, byte B) Pixel(int x, int y, int downsample)
        => ((byte)(x * downsample * 7), (byte)(y * downsample * 5), (byte)((x + y) * downsample * 3));

    public static byte[] ExpectedBgra(int width, int height, int downsample)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var (r, g, b) = Pixel(x, y, downsample);
            var i = (y * width + x) * 4;
            (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (b, g, r, 255);
        }

        return pixels;
    }

    private static string WriteLevel(string path, string series, string instance, string imageType, int width, int height, int downsample)
    {
        var columns = (width + TileEdge - 1) / TileEdge;
        var rows = (height + TileEdge - 1) / TileEdge;
        var frames = new byte[rows * columns * TileEdge * TileEdge * 3];
        var at = 0;
        for (var row = 0; row < rows; row++)
        for (var column = 0; column < columns; column++)
        for (var y = 0; y < TileEdge; y++)
        for (var x = 0; x < TileEdge; x++)
        {
            var (px, py) = (column * TileEdge + x, row * TileEdge + y);
            var (r, g, b) = px < width && py < height ? Pixel(px, py, downsample) : ((byte)255, (byte)255, (byte)255);
            (frames[at], frames[at + 1], frames[at + 2]) = (r, g, b);
            at += 3;
        }

        using var output = new BinaryWriter(File.Create(path));
        WriteFileMeta(output, WholeSlideClass, instance);
        Text(output, 0x0008, 0x0008, "CS", imageType);
        Text(output, 0x0008, 0x0016, "UI", WholeSlideClass);
        Text(output, 0x0008, 0x0018, "UI", instance);
        Text(output, 0x0008, 0x0060, "CS", "SM");
        // A sequence and an item of unknown length, closed by their end markers.
        output.Write((ushort)0x0008);
        output.Write((ushort)0x1140);
        output.Write("SQ"u8);
        output.Write((ushort)0);
        output.Write(uint.MaxValue);
        Marker(output, 0xE000, uint.MaxValue);
        Text(output, 0x0008, 0x1150, "UI", WholeSlideClass);
        Text(output, 0x0008, 0x1155, "UI", instance + ".9");
        Marker(output, 0xE00D, 0);
        Marker(output, 0xE0DD, 0);
        Text(output, 0x0020, 0x000D, "UI", series + ".0");
        Text(output, 0x0020, 0x000E, "UI", series);
        Text(output, 0x0020, 0x9311, "CS", "TILED_FULL");
        Short(output, 0x0028, 0x0002, 3);
        Text(output, 0x0028, 0x0004, "CS", "RGB");
        Short(output, 0x0028, 0x0006, 0);
        Text(output, 0x0028, 0x0008, "IS", (rows * columns).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Short(output, 0x0028, 0x0010, TileEdge);
        Short(output, 0x0028, 0x0011, TileEdge);
        Short(output, 0x0028, 0x0100, 8);
        Short(output, 0x0028, 0x0101, 8);
        Short(output, 0x0028, 0x0102, 7);
        Short(output, 0x0028, 0x0103, 0);
        Element(output, 0x0048, 0x0006, "UL", BitConverter.GetBytes((uint)width));
        Element(output, 0x0048, 0x0007, "UL", BitConverter.GetBytes((uint)height));
        Element(output, 0x0048, 0x0303, "UL", BitConverter.GetBytes(1u));
        Element(output, 0x7FE0, 0x0010, "OB", frames);
        return path;
    }

    private static void WriteFileMeta(BinaryWriter output, string storageClass, string instance)
    {
        using var meta = new MemoryStream();
        using (var writer = new BinaryWriter(meta, Encoding.ASCII, leaveOpen: true))
        {
            Element(writer, 0x0002, 0x0001, "OB", [0, 1]);
            Text(writer, 0x0002, 0x0002, "UI", storageClass);
            Text(writer, 0x0002, 0x0003, "UI", instance);
            Text(writer, 0x0002, 0x0010, "UI", "1.2.840.10008.1.2.1");
            Text(writer, 0x0002, 0x0012, "UI", "1.2.826.0.1.3680043.10.999");
        }

        output.Write(new byte[128]);
        output.Write("DICM"u8);
        Element(output, 0x0002, 0x0000, "UL", BitConverter.GetBytes((uint)meta.Length));
        output.Write(meta.ToArray());
    }

    private static void Marker(BinaryWriter output, ushort element, uint length)
    {
        output.Write((ushort)0xFFFE);
        output.Write(element);
        output.Write(length);
    }

    private static void Text(BinaryWriter output, ushort group, ushort element, string type, string text)
        => Element(output, group, element, type, Encoding.ASCII.GetBytes(text));

    private static void Short(BinaryWriter output, ushort group, ushort element, int value)
        => Element(output, group, element, "US", BitConverter.GetBytes((ushort)value));

    // Explicit little-endian: tag, two-letter type, then a 2-byte length, or 4 bytes after two spare ones.
    private static void Element(BinaryWriter output, ushort group, ushort element, string type, byte[] value)
    {
        if (value.Length % 2 != 0)
            value = [.. value, type is "UI" or "OB" ? (byte)0 : (byte)' '];

        output.Write(group);
        output.Write(element);
        output.Write(Encoding.ASCII.GetBytes(type));
        if (type is "OB" or "OW" or "SQ" or "UN" or "UT")
        {
            output.Write((ushort)0);
            output.Write((uint)value.Length);
        }
        else
        {
            output.Write((ushort)value.Length);
        }

        output.Write(value);
    }
}

/// <summary>Real scans from the OpenSlide test data, fetched by scripts\Get-SlideFixtures.ps1.</summary>
internal static class SlideSamples
{
    public static string PathOrSkip(string file, string? sha256)
    {
        var path = Folders()
            .Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateFiles(folder, file, SearchOption.AllDirectories))
            .FirstOrDefault();
        Assert.SkipWhen(
            path is null,
            $"{file} isn't in this checkout. Run scripts\\Get-SlideFixtures.ps1 (-IncludeLarge for the VMS and BIF scans), or set IMAGES_SLIDE_SAMPLES to the folder that holds it.");
        if (sha256 is not null)
        {
            using var stream = File.OpenRead(path!);
            Assert.Equal(sha256, Convert.ToHexStringLower(SHA256.HashData(stream)));
        }

        return path!;
    }

    public static string ToolOrSkip()
    {
        var path = Folders().Select(folder => Path.Combine(folder, "slidetool", "slidetool.exe")).FirstOrDefault(File.Exists);
        Assert.SkipWhen(path is null, "slidetool.exe isn't in this checkout; run scripts\\Get-SlideFixtures.ps1.");
        return path!;
    }

    /// <summary>OpenSlide's own read of a level 0 region, laid over white, as BGRA.</summary>
    public static byte[] ReadWithSlidetool(string slidetool, string slide, SlideRegion region)
        => RunSlidetool(slidetool, "region", "read", slide, region.X, region.Y, 0, region.Width, region.Height);

    /// <summary>OpenSlide's own read of an associated image, laid over white, as BGRA.</summary>
    public static byte[] ReadAssociatedWithSlidetool(string slidetool, string slide, string name)
        => RunSlidetool(slidetool, "assoc", "read", slide, name);

    // The output PNG goes last on slidetool's command line.
    private static byte[] RunSlidetool(string slidetool, params object[] arguments)
    {
        using var temp = TestDirectory.Create();
        var output = Path.Combine(temp.Path, "out.png");
        var start = new ProcessStartInfo(slidetool)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments.Append(output))
            start.ArgumentList.Add(Convert.ToString(argument, System.Globalization.CultureInfo.InvariantCulture)!);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(120_000), "slidetool didn't finish.");
        Assert.True(process.ExitCode == 0, error.Result);

        // slidetool writes straight alpha; the viewer lays premultiplied pixels over white.
        using var image = new MagickImage(output);
        using var pixels = image.GetPixels();
        var bytes = pixels.ToByteArray(PixelMapping.BGRA)!;
        for (var i = 0; i < bytes.Length; i += 4)
        {
            var alpha = bytes[i + 3];
            for (var channel = 0; channel < 3; channel++)
                bytes[i + channel] = (byte)Math.Round((bytes[i + channel] * alpha + 255.0 * (255 - alpha)) / 255);
            bytes[i + 3] = 255;
        }

        return bytes;
    }

    private static IEnumerable<string> Folders()
    {
        if (Environment.GetEnvironmentVariable("IMAGES_SLIDE_SAMPLES") is { Length: > 0 } configured)
            yield return configured;

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Images.sln")))
            directory = directory.Parent;
        if (directory is not null)
            yield return Path.Combine(directory.FullName, "tests", "Images.Tests", "Fixtures", "slides");
    }
}
