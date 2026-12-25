using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

// The streamed builder reads stripped, Deflate-compressed TIFFs written here a strip at a time. The
// memory test measures the whole test process, so these tests don't run beside others.
[Collection("TimingSensitive")]
public sealed class StreamedTiffPyramidTests
{
    [Fact]
    public void AStreamedPyramid_MatchesTheUsualBuildAtFullSize_AndCloselyBelowIt()
    {
        using var temp = TestDirectory.Create();
        var path = StripTiff.Write(temp.Path, "scan.tif", 3000, 1700);

        var usual = TileService.BuildPyramid(path, Path.Combine(temp.Path, "usual"));
        var streamed = BuildStreamed(path, Path.Combine(temp.Path, "streamed"));

        Assert.Equal(
            (usual.SourceWidth, usual.SourceHeight, usual.MaxLevel, usual.TotalTiles),
            (streamed.SourceWidth, streamed.SourceHeight, streamed.MaxLevel, streamed.TotalTiles));
        // Full size crops the same pixels.
        Assert.Equal(TilePixels(usual, usual.MaxLevel, 5, 3), TilePixels(streamed, streamed.MaxLevel, 5, 3));
        // Two levels down, averaged from the level above instead of resized from the source.
        var expected = TilePixels(usual, usual.MaxLevel - 2, 1, 1);
        var actual = TilePixels(streamed, streamed.MaxLevel - 2, 1, 1);
        Assert.Equal(expected.Length, actual.Length);
        var meanDifference = Enumerable.Range(0, actual.Length).Average(i => Math.Abs(actual[i] - expected[i]));
        Assert.True(meanDifference < 3, $"The quarter-size tile differs from the usual build by {meanDifference:0.00} on average.");
    }

    [Fact]
    public async Task A30000PixelWideTiff_BuildsItsPyramidWithUnder300MB()
    {
        using var temp = TestDirectory.Create();
        var path = StripTiff.Write(temp.Path, "wide.tif", 30_000, 1_200);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var self = Process.GetCurrentProcess();
        var before = self.PrivateMemorySize64;
        var peak = before;
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                self.Refresh();
                peak = Math.Max(peak, self.PrivateMemorySize64);
                Thread.Sleep(10);
            }
        });

        TilePyramidInfo pyramid;
        try
        {
            pyramid = BuildStreamed(path, Path.Combine(temp.Path, "tiles"));
        }
        finally
        {
            stop.Cancel();
            await sampler;
        }

        Assert.Equal((30_000, 1_200, 15), (pyramid.SourceWidth, pyramid.SourceHeight, pyramid.MaxLevel));
        Assert.True(File.Exists(TilePath(pyramid, 15, 117, 4)));
        // Decoded whole, the usual build holds 16 bytes a pixel: 576 MB before its first level.
        var grew = peak - before;
        TestContext.Current.TestOutputHelper?.WriteLine($"{pyramid.SourceWidth} x {pyramid.SourceHeight}: {pyramid.TotalTiles} tiles, the process grew by {grew / (1024 * 1024)} MB.");
        Assert.True(grew < 300L * 1024 * 1024, $"The build grew the process by {grew:N0} bytes.");
    }

    private static TilePyramidInfo BuildStreamed(string path, string cacheRoot)
    {
        TileService.StreamTiffs = true;
        try
        {
            return TileService.BuildPyramid(path, cacheRoot);
        }
        finally
        {
            TileService.StreamTiffs = false;
        }
    }

    private static string TilePath(TilePyramidInfo pyramid, int level, int column, int row)
        => Path.Combine(pyramid.CacheDirectory, level.ToString(System.Globalization.CultureInfo.InvariantCulture), $"{column}_{row}.webp");

    private static byte[] TilePixels(TilePyramidInfo pyramid, int level, int column, int row)
    {
        using var tile = new MagickImage(TilePath(pyramid, level, column, row));
        using var pixels = tile.GetPixels();
        return pixels.ToByteArray(PixelMapping.RGB)!;
    }
}

/// <summary>An 8-bit RGB TIFF in Deflate-compressed strips of 16 rows, written one strip at a time.</summary>
internal static class StripTiff
{
    private const int RowsPerStrip = 16;

    public static string Write(string directory, string name, int width, int height)
    {
        var path = Path.Combine(directory, name);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite);
        using var output = new BinaryWriter(file);
        output.Write("II"u8);
        output.Write((ushort)42);
        output.Write(0u);

        var strips = (height + RowsPerStrip - 1) / RowsPerStrip;
        var offsets = new uint[strips];
        var counts = new uint[strips];
        var raw = new byte[width * 3 * RowsPerStrip];
        for (var strip = 0; strip < strips; strip++)
        {
            var rows = Math.Min(RowsPerStrip, height - strip * RowsPerStrip);
            for (var row = 0; row < rows; row++)
            for (var x = 0; x < width; x++)
            {
                var y = strip * RowsPerStrip + row;
                var i = (row * width + x) * 3;
                raw[i] = (byte)(x * 255L / Math.Max(1, width - 1));
                raw[i + 1] = (byte)(y * 255L / Math.Max(1, height - 1));
                raw[i + 2] = (byte)(128 + 100 * Math.Sin(x / 23.0) * Math.Cos(y / 31.0));
            }

            using var compressed = new MemoryStream();
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
                zlib.Write(raw, 0, width * 3 * rows);
            offsets[strip] = (uint)file.Position;
            counts[strip] = (uint)compressed.Length;
            compressed.Position = 0;
            compressed.CopyTo(file);
        }

        var bitsPosition = (uint)file.Position;
        output.Write((ushort)8); output.Write((ushort)8); output.Write((ushort)8);
        var offsetsPosition = (uint)file.Position;
        foreach (var offset in offsets) output.Write(offset);
        var countsPosition = (uint)file.Position;
        foreach (var count in counts) output.Write(count);
        if (file.Position % 2 == 1) output.Write((byte)0);

        var ifd = (uint)file.Position;
        var entries = new (ushort Tag, ushort Type, uint Count, uint Value)[]
        {
            (256, 4, 1, (uint)width),
            (257, 4, 1, (uint)height),
            (258, 3, 3, bitsPosition),
            (259, 3, 1, 8),
            (262, 3, 1, 2),
            (273, 4, (uint)strips, strips == 1 ? offsets[0] : offsetsPosition),
            (277, 3, 1, 3),
            (278, 4, 1, RowsPerStrip),
            (279, 4, (uint)strips, strips == 1 ? counts[0] : countsPosition),
            (284, 3, 1, 1),
        };
        output.Write((ushort)entries.Length);
        foreach (var (tag, type, count, value) in entries)
        {
            output.Write(tag);
            output.Write(type);
            output.Write(count);
            output.Write(value);
        }

        output.Write(0u);
        file.Position = 4;
        output.Write(ifd);
        return path;
    }
}
