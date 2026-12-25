using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Images.Services;

namespace Images.Tests;

public sealed class PngCicpTests
{
    // SMPTE ST 2084, written out here so the fixture doesn't come from the code it checks.
    private static ushort PqSignal(double nits)
    {
        const double m1 = 2610.0 / 16384, m2 = 2523.0 / 4096 * 128, c1 = 3424.0 / 4096, c2 = 2413.0 / 4096 * 32, c3 = 2392.0 / 4096 * 32;
        var y = Math.Pow(nits / 10000, m1);
        return (ushort)Math.Round(Math.Pow((c1 + c2 * y) / (1 + c3 * y), m2) * 65535);
    }

    private static int SrgbByte(double linear)
        => (int)Math.Round(255 * (linear <= 0.0031308 ? linear * 12.92 : 1.055 * Math.Pow(linear, 1 / 2.4) - 0.055));

    [Fact]
    public void PqLabelledPng_IsMappedFromLight_AndDetailsNamesItsLabelAndLevels()
    {
        // 203 nit white, a 1,000 nit highlight and a 100 nit BT.2020 red, graded on a 1,000 nit display.
        ushort white = PqSignal(203), highlight = PqSignal(1000), red = PqSignal(100);
        ushort[] samples = [white, white, white, highlight, highlight, highlight, red, 0, 0];
        var pixels = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteUInt16BigEndian(pixels.AsSpan(i * 2), samples[i]);
        var mastering = new byte[24];
        ushort[] chromaticities = [35400, 14600, 8500, 39850, 6550, 2300, 15635, 16450];
        for (var i = 0; i < chromaticities.Length; i++)
            BinaryPrimitives.WriteUInt16BigEndian(mastering.AsSpan(i * 2), chromaticities[i]);
        BinaryPrimitives.WriteUInt32BigEndian(mastering.AsSpan(16), 10_000_000);
        BinaryPrimitives.WriteUInt32BigEndian(mastering.AsSpan(20), 50);
        var levels = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(levels, 10_000_000);
        BinaryPrimitives.WriteUInt32BigEndian(levels.AsSpan(4), 4_000_000);
        var png = Png(3, 16, pixels, ("cICP", [9, 16, 0, 1]), ("mDCV", mastering), ("cLLI", levels));

        // Reinhard with the cLLI level as white; the red moves to Rec.709 by BT.2087's matrix.
        var peak = 1000 / 203.0;
        double Reinhard(double l) => l * (1 + l / (peak * peak)) / (1 + l);
        int[] expected = [SrgbByte(Reinhard(1)), 255, SrgbByte(Reinhard(1.6605 * 100 / 203.0))];

        var before = ImageLoader.HdrToneMapOperator;
        ImageLoader.HdrToneMapOperator = ToneMapOperator.Reinhard;
        try
        {
            WindowThread.Run(() =>
            {
                var result = ImageLoader.LoadRasterBytes(png, "pq.png", ".png");
                var drawn = Pixels((BitmapSource)result.Image);
                Assert.Contains("Reinhard", result.DecoderUsed);
                Assert.InRange(drawn[0].R, expected[0] - 2, expected[0] + 2);
                Assert.Equal(drawn[0].R, drawn[0].B);
                Assert.InRange(drawn[1].G, expected[1] - 2, expected[1]);
                Assert.InRange(drawn[2].R, expected[2] - 2, expected[2] + 2);
                Assert.True(drawn[2].G <= 2 && drawn[2].B <= 2, $"red came out {drawn[2]}");
            });
        }
        finally
        {
            ImageLoader.HdrToneMapOperator = before;
        }

        using var folder = TestDirectory.Create();
        var path = Path.Combine(folder.Path, "pq.png");
        File.WriteAllBytes(path, png);
        var facts = ImageColorAnalysisService.Read(path).Rows.ToDictionary(fact => fact.Label, fact => fact.Value);
        Assert.Equal("BT.2020 primaries, PQ transfer (HDR)", facts["Color label (cICP)"]);
        Assert.Equal($"0.005 to {1000.ToString("N0", CultureInfo.CurrentCulture)} nits", facts["Mastering display"]);
        Assert.Equal(
            $"Brightest pixel {1000.ToString("N0", CultureInfo.CurrentCulture)} nits, brightest frame average 400 nits",
            facts["Light levels"]);
    }

    [Fact]
    public void DisplayP3LabelledPng_MatchesItsIccTaggedTwin_AndUnlabelledPngIsUntouched()
    {
        byte[] pixels = [255, 0, 0, 0, 255, 0, 0, 0, 255, 128, 64, 200];
        var plain = Png(4, 8, pixels);
        var labelled = Png(4, 8, pixels, ("sRGB", [0]), ("cICP", [12, 13, 0, 1]));
        var twin = Png(4, 8, pixels, ("iCCP", Iccp(IccMatrixProfile.DisplayP3)));

        Assert.Same(plain, PngColorChunks.WithIccProfileForCicp(plain));
        WindowThread.Run(() =>
        {
            var plainPixels = Pixels((BitmapSource)ImageLoader.LoadRasterBytes(plain, "plain.png", ".png").Image);
            var labelledPixels = Pixels((BitmapSource)ImageLoader.LoadRasterBytes(labelled, "p3.png", ".png").Image);
            var twinPixels = Pixels((BitmapSource)ImageLoader.LoadRasterBytes(twin, "twin.png", ".png").Image);
            for (var i = 0; i < twinPixels.Length; i++)
            {
                Assert.InRange(labelledPixels[i].R, twinPixels[i].R - 2, twinPixels[i].R + 2);
                Assert.InRange(labelledPixels[i].G, twinPixels[i].G - 2, twinPixels[i].G + 2);
                Assert.InRange(labelledPixels[i].B, twinPixels[i].B - 2, twinPixels[i].B + 2);
            }
            // The mixed color is the one Display P3 moves, and the plain file keeps its bytes.
            Assert.NotEqual(plainPixels[3], labelledPixels[3]);
            Assert.Equal((128, 64, 200), (plainPixels[3].R, plainPixels[3].G, plainPixels[3].B));
        });
    }

    private static (int R, int G, int B)[] Pixels(BitmapSource source)
    {
        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = converted.PixelWidth * 4;
        var buffer = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(buffer, stride, 0);
        var result = new (int R, int G, int B)[converted.PixelWidth];
        for (var x = 0; x < result.Length; x++)
            result[x] = (buffer[x * 4 + 2], buffer[x * 4 + 1], buffer[x * 4]);
        return result;
    }

    private static byte[] Iccp(byte[] profile)
    {
        using var output = new MemoryStream();
        output.Write("Display P3"u8);
        output.WriteByte(0);
        output.WriteByte(0);
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(profile);
        return output.ToArray();
    }

    /// <summary>A one-row RGB PNG with these chunks between IHDR and IDAT.</summary>
    private static byte[] Png(int width, int depth, byte[] row, params (string Type, byte[] Data)[] chunks)
    {
        using var file = new MemoryStream();
        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), 1);
        header[8] = (byte)depth;
        header[9] = 2;
        Chunk(file, "IHDR", header);
        foreach (var (type, data) in chunks)
            Chunk(file, type, data);
        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.WriteByte(0);
            zlib.Write(row);
        }
        Chunk(file, "IDAT", packed.ToArray());
        Chunk(file, "IEND", []);
        return file.ToArray();
    }

    private static void Chunk(Stream stream, string type, byte[] data)
    {
        var number = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(number, (uint)data.Length);
        stream.Write(number);
        var content = new byte[4 + data.Length];
        Encoding.ASCII.GetBytes(type, content);
        data.CopyTo(content, 4);
        stream.Write(content);
        BinaryPrimitives.WriteUInt32BigEndian(number, Crc32Checksum.Compute(content));
        stream.Write(number);
    }
}
