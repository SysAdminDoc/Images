using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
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

    public static string Write(string directory, string name, int width, int height, int[] downsamples, string? description = null)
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
