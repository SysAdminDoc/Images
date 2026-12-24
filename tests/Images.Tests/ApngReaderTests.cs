using System.Buffers.Binary;
using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

// V140-24: ImageMagick reads APNG only through ffmpeg, which the delegate policy blocks, so an
// animated PNG used to open as its first frame.
public sealed class ApngReaderTests
{
    private static readonly (byte B, byte G, byte R, byte A) Red = (0, 0, 255, 255);
    private static readonly (byte B, byte G, byte R, byte A) Green = (0, 255, 0, 255);
    private static readonly (byte B, byte G, byte R, byte A) Clear = (0, 0, 0, 0);

    [Theory]
    [InlineData(".png")]
    [InlineData(".apng")]
    public void Load_PlaysEveryFrameWithItsDelayAndLoopCount(string extension)
    {
        var result = ImageLoader.LoadRasterBytes(ApngFixture.FourFrames(), "moving" + extension, extension);

        var animation = Assert.IsType<AnimationSequence>(result.Animation);
        Assert.Equal(4, animation.Frames.Count);
        Assert.Equal([50, 100, 1000, 100], animation.Delays.Select(delay => (int)delay.TotalMilliseconds));
        Assert.Equal(3, animation.LoopCount);
        Assert.Equal((4, 4), (result.PixelWidth, result.PixelHeight));
    }

    [Fact]
    public void Compose_FollowsEachDisposeAndBlendRule()
    {
        var animation = Assert.IsType<ApngReader.Animation>(ApngReader.Split(ApngFixture.FourFrames()));
        var frames = ApngReader.Compose(animation, Decode).ToList();

        Assert.Equal(Red, Pixel(frames[0], 0, 0));

        // Half-transparent blue drawn over red.
        var blended = Pixel(frames[1], 0, 0);
        Assert.Equal(255, blended.A);
        Assert.InRange(blended.B, 126, 130);
        Assert.InRange(blended.R, 125, 129);
        Assert.Equal(Red, Pixel(frames[1], 3, 3));

        // The blue frame cleared its area afterwards, and green replaced the bottom right.
        Assert.Equal(Clear, Pixel(frames[2], 0, 0));
        Assert.Equal(Green, Pixel(frames[2], 3, 3));
        Assert.Equal(Red, Pixel(frames[2], 3, 0));

        // Green went back to what was under it, and a clear pixel replaced one corner outright.
        Assert.Equal(Red, Pixel(frames[3], 2, 2));
        Assert.Equal(Clear, Pixel(frames[3], 3, 3));
        Assert.Equal(Clear, Pixel(frames[3], 1, 1));
    }

    [Fact]
    public void Load_PngWithoutAnimationChunk_TakesTheStillPath()
    {
        using var image = new MagickImage(MagickColors.Red, 4, 4);

        var result = ImageLoader.LoadRasterBytes(image.ToByteArray(MagickFormat.Png), "still.png", ".png");

        Assert.Null(result.Animation);
        Assert.DoesNotContain("APNG", result.DecoderUsed);
    }

    private static (int Width, int Height, byte[] Bgra) Decode(byte[] png)
    {
        using var image = new MagickImage(png);
        image.Alpha(AlphaAction.Set);
        return ((int)image.Width, (int)image.Height, image.GetPixels().ToByteArray(PixelMapping.BGRA)!);
    }

    private static (byte B, byte G, byte R, byte A) Pixel(byte[] canvas, int x, int y)
    {
        var at = (y * 4 + x) * 4;
        return (canvas[at], canvas[at + 1], canvas[at + 2], canvas[at + 3]);
    }
}

/// <summary>Builds APNG files from solid-color frames, since ImageMagick here can't write them.</summary>
internal static class ApngFixture
{
    public static byte[] FourFrames()
        => Build(
            plays: 3,
            (0, 0, 4, 4, MagickColors.Red, 50, 1000, ApngReader.DisposeNone, ApngReader.BlendSource),
            (0, 0, 2, 2, new MagickColor(0, 0, 65535, 128 * 257), 10, 0, ApngReader.DisposeBackground, ApngReader.BlendOver),
            (2, 2, 2, 2, MagickColors.Lime, 1, 1, ApngReader.DisposePrevious, ApngReader.BlendSource),
            (3, 3, 1, 1, MagickColors.Transparent, 0, 100, ApngReader.DisposeNone, ApngReader.BlendSource));

    /// <param name="frames">The first frame covers the whole canvas and is the default image.</param>
    public static byte[] Build(
        uint plays,
        params (uint X, uint Y, uint Width, uint Height, MagickColor Color, ushort DelayNumerator, ushort DelayDenominator, byte Dispose, byte Blend)[] frames)
    {
        var chunks = ReadChunks(Encode(frames[0].Color, frames[0].Width, frames[0].Height));
        using var output = new MemoryStream();
        output.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        var sequence = 0u;

        foreach (var (type, data) in chunks)
        {
            if (type == "IEND")
                break;
            if (type == "IDAT" && sequence == 0)
                WriteChunk(output, "fcTL", Control(sequence++, frames[0]));
            WriteChunk(output, type, data);
            if (type == "IHDR")
            {
                var control = new byte[8];
                BinaryPrimitives.WriteUInt32BigEndian(control, (uint)frames.Length);
                BinaryPrimitives.WriteUInt32BigEndian(control.AsSpan(4), plays);
                WriteChunk(output, "acTL", control);
            }
        }

        foreach (var frame in frames.Skip(1))
        {
            WriteChunk(output, "fcTL", Control(sequence++, frame));
            var pixels = ReadChunks(Encode(frame.Color, frame.Width, frame.Height))
                .Where(chunk => chunk.Type == "IDAT")
                .SelectMany(chunk => chunk.Data)
                .ToArray();
            var data = new byte[4 + pixels.Length];
            BinaryPrimitives.WriteUInt32BigEndian(data, sequence++);
            pixels.CopyTo(data, 4);
            WriteChunk(output, "fdAT", data);
        }

        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static byte[] Encode(MagickColor color, uint width, uint height)
    {
        // Every frame has to share the header's layout: 8-bit RGBA. (The policy refuses the PNG32 coder.)
        using var image = new MagickImage(color, width, height);
        image.Settings.SetDefine(MagickFormat.Png, "color-type", "6");
        image.Settings.SetDefine(MagickFormat.Png, "bit-depth", "8");
        return image.ToByteArray(MagickFormat.Png);
    }

    private static byte[] Control(uint sequence, (uint X, uint Y, uint Width, uint Height, MagickColor Color, ushort DelayNumerator, ushort DelayDenominator, byte Dispose, byte Blend) frame)
    {
        var data = new byte[26];
        BinaryPrimitives.WriteUInt32BigEndian(data, sequence);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4), frame.Width);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), frame.Height);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(12), frame.X);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(16), frame.Y);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(20), frame.DelayNumerator);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(22), frame.DelayDenominator);
        data[24] = frame.Dispose;
        data[25] = frame.Blend;
        return data;
    }

    private static List<(string Type, byte[] Data)> ReadChunks(byte[] png)
    {
        var chunks = new List<(string, byte[])>();
        for (var position = 8; position + 12 <= png.Length;)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(position));
            chunks.Add((System.Text.Encoding.ASCII.GetString(png, position + 4, 4), png.AsSpan(position + 8, length).ToArray()));
            position += 12 + length;
        }

        return chunks;
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        var content = new byte[4 + data.Length];
        System.Text.Encoding.ASCII.GetBytes(type).CopyTo(content, 0);
        data.CopyTo(content, 4);
        var number = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(number, (uint)data.Length);
        stream.Write(number);
        stream.Write(content);
        BinaryPrimitives.WriteUInt32BigEndian(number, Crc32Checksum.Compute(content));
        stream.Write(number);
    }
}
