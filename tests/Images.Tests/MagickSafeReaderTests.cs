using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class MagickSafeReaderTests
{
    // V140-179: every read carries a LibRaw ceiling under the decode host's job limit, a caller's own
    // ceiling wins, the caller's settings come back unchanged and a camera's own RAW still decodes.
    // ImageMagick 7.1.2-37 applies dng:max-raw-memory only after libraw_unpack, so whether LibRaw
    // refuses a file over it can't be shown until that's fixed upstream (Roadmap_Blocked V140-179).
    [Fact]
    public void RawReads_CarryAMemoryCeilingBelowTheHostLimit()
    {
        Assert.True((long)MagickSafeReader.MaxRawMemoryMegabytes * 1024 * 1024 < DecodeHostPool.DefaultMemoryLimitBytes);
        using (var ceiling = new MagickSafeReader.RawMemoryCeiling(null))
            Assert.Equal("2048", ceiling.Settings.GetDefine(MagickFormat.Dng, "max-raw-memory"));
        var callers = new MagickReadSettings();
        callers.SetDefine(MagickFormat.Dng, "max-raw-memory", "1");
        using (var ceiling = new MagickSafeReader.RawMemoryCeiling(callers))
            Assert.Equal("1", ceiling.Settings.GetDefine(MagickFormat.Dng, "max-raw-memory"));

        var raw = RawSamples.PathOrSkip("canon24");
        var plain = new MagickReadSettings();
        // The M50 is a 6000 x 4000 sensor; anything near that is the sensor image, not a preview.
        using (var image = MagickSafeReader.Read(raw, plain))
            Assert.InRange(Math.Max(image.Width, image.Height), 6000u, 6100u);
        Assert.Null(plain.GetDefine(MagickFormat.Dng, "max-raw-memory"));
    }

    [Fact]
    public void ReadCollection_Bytes_DecodesEveryFrameThroughTheConfiguredRuntime()
    {
        var bytes = BuildAnimatedGif();

        using var collection = MagickSafeReader.ReadCollection(bytes);

        Assert.Equal(2, collection.Count);
        // Reaching a successful multi-frame decode means the native coder allowlist and resource
        // limits were installed first: CodecRuntime.Configure() ran on this path.
        Assert.NotSame(CodecRuntimeStatus.Unconfigured, CodecRuntime.Status);
    }

    [Fact]
    public void ReadCollection_Bytes_RejectsNull()
        => Assert.Throws<ArgumentNullException>(() => MagickSafeReader.ReadCollection((byte[])null!));

    // These have no signature, so ImageMagick can only tell them apart by extension.
    [Theory]
    [InlineData(".ico", MagickFormat.Ico)]
    [InlineData(".cur", MagickFormat.Cur)]
    [InlineData(".tga", MagickFormat.Tga)]
    [InlineData(".targa", MagickFormat.Tga)]
    [InlineData(".pct", MagickFormat.Pict)]
    [InlineData(".pict", MagickFormat.Pict)]
    [InlineData(".six", MagickFormat.Sixel)]
    [InlineData(".sixel", MagickFormat.Sixel)]
    [InlineData(".wbmp", MagickFormat.Wbmp)]
    [InlineData(".otb", MagickFormat.Otb)]
    [InlineData(".fax", MagickFormat.Fax)]
    [InlineData(".g3", MagickFormat.Fax)]
    public void SignaturelessFormat_OpensInTheViewerAndEveryReader(string extension, MagickFormat format)
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "plain" + extension);
        using (var image = new MagickImage(MagickColors.White, 32, 24))
            image.Write(path, format);

        using (var read = MagickSafeReader.Read(path))
            Assert.True(read.Width >= 32 && read.Height > 0);
        using (var ping = MagickSafeReader.Ping(path))
            Assert.True(ping.Width >= 32);
        using (var all = MagickSafeReader.ReadCollection(path))
            Assert.Single(all);
        Assert.Equal(1, MagickSafeReader.CountFrames(path));
        Assert.True(ImageLoader.Load(path).PixelWidth >= 32);
    }

    [Fact]
    public void Icon_KeepsEverySizeAsAFrame()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "app.ico");
        using (var sizes = new MagickImageCollection())
        {
            foreach (var size in new uint[] { 16, 32, 64 })
                sizes.Add(new MagickImage(MagickColors.Teal, size, size));
            sizes.Write(path);
        }

        Assert.Equal(3, MagickSafeReader.CountFrames(path));
        Assert.Equal(3, ImageLoader.Load(path).Pages?.PageCount);
    }

    [Fact]
    public void CameraRaw_DecodesTheSensorImageInsteadOfTheTiffPreview()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "shot.dng");
        File.WriteAllBytes(path, BuildDngWithPreview(previewSize: 16, rawWidth: 128, rawHeight: 96));

        using (var ping = MagickSafeReader.Ping(path))
            Assert.Equal((128u, 96u), (ping.Width, ping.Height));
        using (var read = MagickSafeReader.Read(File.ReadAllBytes(path), ".dng"))
            Assert.Equal((128u, 96u), (read.Width, read.Height));
        var loaded = ImageLoader.Load(path);
        Assert.Equal((128, 96), (loaded.PixelWidth, loaded.PixelHeight));
    }

    [Theory]
    [InlineData(".dng")]
    [InlineData(".arw")]
    [InlineData(".tga")]
    [InlineData(".ico")]
    public void MislabeledPhoto_StillOpensByItsContent(string extension)
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "really-a-jpeg" + extension);
        using (var image = new MagickImage(MagickColors.Orange, 40, 30))
            image.Write(path, MagickFormat.Jpeg);

        using var read = MagickSafeReader.Read(path);

        Assert.Equal(MagickFormat.Jpeg, read.Format);
        Assert.Equal((40u, 30u), (read.Width, read.Height));
    }

    [Fact]
    public void Read_LeavesTheCallersSettingsAlone()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "plain.tga");
        using (var image = new MagickImage(MagickColors.White, 32, 24))
            image.Write(path, MagickFormat.Tga);
        var settings = new MagickReadSettings { FrameIndex = 0, FrameCount = 1 };

        MagickSafeReader.Read(path, settings).Dispose();

        Assert.Equal(MagickFormat.Unknown, settings.Format);
    }

    /// <summary>
    /// A DNG laid out the way cameras do it: the first TIFF directory is a small RGB preview and
    /// the sensor data sits in a sub-directory.
    /// </summary>
    internal static byte[] BuildDngWithPreview(int previewSize, int rawWidth, int rawHeight)
    {
        const ushort Byte = 1, Ascii = 2, Short = 3, Long = 4, SRational = 10, Rational = 5;
        var preview = Enumerable.Repeat((byte)90, previewSize * previewSize * 3).ToArray();
        var sensor = new byte[rawWidth * rawHeight * 2];
        for (var i = 0; i < rawWidth * rawHeight; i++)
            BitConverter.GetBytes((ushort)(2000 + i % rawWidth * 200)).CopyTo(sensor, i * 2);

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("II"u8);
        writer.Write((ushort)42);
        writer.Write(8 + preview.Length + sensor.Length);
        writer.Write(preview);
        var sensorOffset = (int)stream.Position;
        writer.Write(sensor);

        static byte[] Shorts(params ushort[] values) => values.SelectMany(BitConverter.GetBytes).ToArray();
        static byte[] Longs(params int[] values) => values.SelectMany(BitConverter.GetBytes).ToArray();

        void Directory(params (ushort Tag, ushort Type, int Count, byte[] Value)[] entries)
        {
            var overflow = (int)stream.Position + 2 + entries.Length * 12 + 4;
            var tail = new List<byte>();
            writer.Write((ushort)entries.Length);
            foreach (var (tag, type, count, value) in entries.OrderBy(entry => entry.Tag))
            {
                writer.Write(tag);
                writer.Write(type);
                writer.Write(count);
                if (value.Length <= 4)
                {
                    writer.Write(value);
                    writer.Write(new byte[4 - value.Length]);
                    continue;
                }

                writer.Write(overflow + tail.Count);
                tail.AddRange(value);
            }

            writer.Write(0);
            writer.Write(tail.ToArray());
        }

        // Preview directory: 13 entries, then its overflow data, then the sensor directory.
        var matrix = Longs(1, 1, 0, 1, 0, 1, 0, 1, 1, 1, 0, 1, 0, 1, 0, 1, 1, 1);
        var model = "Test Camera\0"u8.ToArray();
        (ushort, ushort, int, byte[])[] PreviewEntries(int sensorDirectory) =>
        [
            (254, Long, 1, Longs(1)),
            (256, Long, 1, Longs(previewSize)),
            (257, Long, 1, Longs(previewSize)),
            (258, Short, 3, Shorts(8, 8, 8)),
            (259, Short, 1, Shorts(1)),
            (262, Short, 1, Shorts(2)),
            (271, Ascii, model.Length, model),
            (272, Ascii, model.Length, model),
            (273, Long, 1, Longs(8)),
            (277, Short, 1, Shorts(3)),
            (278, Long, 1, Longs(previewSize)),
            (279, Long, 1, Longs(preview.Length)),
            (330, Long, 1, Longs(sensorDirectory)),
            (50706, Byte, 4, [1, 4, 0, 0]),
            (50708, Ascii, model.Length, model),
            (50721, SRational, 9, matrix),
            (50728, Rational, 3, Longs(1, 1, 1, 1, 1, 1)),
            (50778, Short, 1, Shorts(21)),
        ];

        var start = stream.Position;
        Directory(PreviewEntries(0));
        var sensorDirectory = (int)stream.Position;
        stream.Position = start;
        Directory(PreviewEntries(sensorDirectory));
        Directory(
            (254, Long, 1, Longs(0)),
            (256, Long, 1, Longs(rawWidth)),
            (257, Long, 1, Longs(rawHeight)),
            (258, Short, 1, Shorts(16)),
            (259, Short, 1, Shorts(1)),
            (262, Short, 1, Shorts(32803)),
            (273, Long, 1, Longs(sensorOffset)),
            (277, Short, 1, Shorts(1)),
            (278, Long, 1, Longs(rawHeight)),
            (279, Long, 1, Longs(sensor.Length)),
            (33421, Short, 2, Shorts(2, 2)),
            (33422, Byte, 4, [0, 1, 1, 2]),
            (50717, Long, 1, Longs(65535)));
        return stream.ToArray();
    }

    private static byte[] BuildAnimatedGif()
    {
        using var collection = new MagickImageCollection
        {
            new MagickImage(MagickColors.Red, 6, 4) { Format = MagickFormat.Gif, AnimationDelay = 10 },
            new MagickImage(MagickColors.Blue, 6, 4) { Format = MagickFormat.Gif, AnimationDelay = 10 },
        };
        using var stream = new MemoryStream();
        collection.Write(stream);
        return stream.ToArray();
    }
}
