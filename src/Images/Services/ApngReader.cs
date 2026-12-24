using System.Buffers.Binary;
using System.IO;

namespace Images.Services;

/// <summary>
/// Reads animated PNG. ImageMagick reads APNG only through ffmpeg, which the delegate policy
/// blocks, so this splits the file into one ordinary PNG per frame for the PNG decoder and lays
/// the frames on a canvas by each one's dispose and blend rules (APNG 1.0 spec).
/// </summary>
internal static class ApngReader
{
    internal const byte DisposeNone = 0;
    internal const byte DisposeBackground = 1;
    internal const byte DisposePrevious = 2;
    internal const byte BlendSource = 0;
    internal const byte BlendOver = 1;

    private const int MaxChunksBeforePixels = 1024;

    private static ReadOnlySpan<byte> Signature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <param name="Png">The frame as a complete PNG of its own size.</param>
    internal sealed record Frame(int X, int Y, int Width, int Height, TimeSpan Delay, byte Dispose, byte Blend, byte[] Png);

    /// <param name="LoopCount">0 plays forever, as for GIF.</param>
    internal sealed record Animation(int Width, int Height, int LoopCount, IReadOnlyList<Frame> Frames);

    /// <summary>True when an acTL chunk comes before the pixel data, which is what makes a PNG animated.</summary>
    public static bool IsAnimated(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 8 || !bytes[..8].SequenceEqual(Signature))
            return false;

        var position = 8;
        for (var i = 0; i < MaxChunksBeforePixels && position + 8 <= bytes.Length; i++)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes[position..]);
            var type = bytes.Slice(position + 4, 4);
            if (type.SequenceEqual("acTL"u8))
                return true;
            if (type.SequenceEqual("IDAT"u8) || type.SequenceEqual("IEND"u8) || length > int.MaxValue - 12)
                return false;
            position += 12 + (int)length;
        }

        return false;
    }

    /// <summary>
    /// Splits an APNG into its frames. Null when the file isn't an APNG with at least two frames;
    /// <see cref="InvalidDataException"/> when its chunks contradict each other.
    /// </summary>
    public static Animation? Split(byte[] bytes)
    {
        if (!IsAnimated(bytes))
            return null;

        byte[]? header = null;
        var loopCount = 0;
        var declaredFrames = 0u;
        var shared = new List<byte[]>();
        var frames = new List<Frame>();
        FrameParts? current = null;
        var seenPixels = false;
        var position = 8;

        while (position + 12 <= bytes.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(position));
            if (length > int.MaxValue || position + 12L + length > bytes.Length)
                throw new InvalidDataException("A PNG chunk runs past the end of the file.");

            var type = bytes.AsSpan(position + 4, 4);
            var data = bytes.AsMemory(position + 8, (int)length);
            if (type.SequenceEqual("IHDR"u8))
            {
                if (length != 13)
                    throw new InvalidDataException("The PNG header has the wrong length.");
                header = data.ToArray();
            }
            else if (type.SequenceEqual("acTL"u8))
            {
                if (length != 8)
                    throw new InvalidDataException("The animation control chunk has the wrong length.");
                declaredFrames = BinaryPrimitives.ReadUInt32BigEndian(data.Span);
                loopCount = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(data.Span[4..]), int.MaxValue);
            }
            else if (type.SequenceEqual("fcTL"u8))
            {
                if (length != 26 || header is null)
                    throw new InvalidDataException("A frame control chunk is malformed.");
                Finish(current, header, shared, frames);
                current = FrameParts.Read(data.Span, header);
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                // The default image is the first frame only when a frame control chunk came before it.
                seenPixels = true;
                current?.Data.Add(data);
            }
            else if (type.SequenceEqual("fdAT"u8))
            {
                if (length < 4 || current is null)
                    throw new InvalidDataException("Frame data comes without its frame control chunk.");
                current.Data.Add(data[4..]);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                break;
            }
            else if (!seenPixels)
            {
                // Palette, transparency, gamma and color profile apply to every frame.
                shared.Add(bytes.AsSpan(position, 12 + (int)length).ToArray());
            }

            position += 12 + (int)length;
        }

        if (header is null)
            return null;
        Finish(current, header, shared, frames);
        if (frames.Count < 2 || frames.Count > declaredFrames)
            return null;

        return new Animation(
            (int)BinaryPrimitives.ReadUInt32BigEndian(header),
            (int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4)),
            loopCount,
            frames);
    }

    /// <summary>
    /// The frames as shown, each the size of the whole canvas in BGRA with straight alpha.
    /// <paramref name="decode"/> turns one frame's PNG into its width, height and BGRA pixels.
    /// </summary>
    public static IEnumerable<byte[]> Compose(Animation animation, Func<byte[], (int Width, int Height, byte[] Bgra)> decode)
    {
        var stride = animation.Width * 4;
        var canvas = new byte[stride * animation.Height];
        byte[]? saved = null;

        for (var index = 0; index < animation.Frames.Count; index++)
        {
            var frame = animation.Frames[index];
            var (width, height, pixels) = decode(frame.Png);
            if (width != frame.Width || height != frame.Height || pixels.Length < width * height * 4)
                throw new InvalidDataException("A frame decoded to a different size than its control chunk says.");

            // A first frame can't go back to a previous one; the spec treats that as clearing.
            var dispose = index == 0 && frame.Dispose == DisposePrevious ? DisposeBackground : frame.Dispose;
            if (dispose == DisposePrevious)
                saved = (byte[])canvas.Clone();

            Draw(canvas, stride, frame, pixels);
            yield return (byte[])canvas.Clone();

            if (dispose == DisposeBackground)
                Clear(canvas, stride, frame);
            else if (dispose == DisposePrevious && saved is not null)
                Restore(canvas, saved, stride, frame);
        }
    }

    private static void Draw(byte[] canvas, int stride, Frame frame, byte[] pixels)
    {
        for (var row = 0; row < frame.Height; row++)
        {
            var source = row * frame.Width * 4;
            var target = (frame.Y + row) * stride + frame.X * 4;
            if (frame.Blend == BlendSource)
            {
                Buffer.BlockCopy(pixels, source, canvas, target, frame.Width * 4);
                continue;
            }

            for (var column = 0; column < frame.Width; column++, source += 4, target += 4)
                Over(pixels, source, canvas, target);
        }
    }

    // Straight-alpha "over": the frame pixel on top of what the canvas already holds.
    private static void Over(byte[] source, int s, byte[] canvas, int t)
    {
        int sourceAlpha = source[s + 3];
        if (sourceAlpha == 0)
            return;
        if (sourceAlpha == 255)
        {
            Buffer.BlockCopy(source, s, canvas, t, 4);
            return;
        }

        int below = canvas[t + 3] * (255 - sourceAlpha);
        var alpha = sourceAlpha * 255 + below;
        for (var channel = 0; channel < 3; channel++)
            canvas[t + channel] = (byte)((source[s + channel] * sourceAlpha * 255 + canvas[t + channel] * below + alpha / 2) / alpha);
        canvas[t + 3] = (byte)((alpha + 127) / 255);
    }

    private static void Clear(byte[] canvas, int stride, Frame frame)
    {
        for (var row = 0; row < frame.Height; row++)
            Array.Clear(canvas, (frame.Y + row) * stride + frame.X * 4, frame.Width * 4);
    }

    private static void Restore(byte[] canvas, byte[] saved, int stride, Frame frame)
    {
        for (var row = 0; row < frame.Height; row++)
        {
            var offset = (frame.Y + row) * stride + frame.X * 4;
            Buffer.BlockCopy(saved, offset, canvas, offset, frame.Width * 4);
        }
    }

    private static void Finish(FrameParts? parts, byte[] header, List<byte[]> shared, List<Frame> frames)
    {
        if (parts is null || parts.Data.Count == 0)
            return;
        frames.Add(parts.ToFrame(header, shared));
    }

    private sealed class FrameParts
    {
        private FrameParts(int x, int y, int width, int height, TimeSpan delay, byte dispose, byte blend)
        {
            X = x;
            Y = y;
            Width = width;
            Height = height;
            Delay = delay;
            Dispose = dispose;
            Blend = blend;
        }

        public int X { get; }
        public int Y { get; }
        public int Width { get; }
        public int Height { get; }
        public TimeSpan Delay { get; }
        public byte Dispose { get; }
        public byte Blend { get; }
        public List<ReadOnlyMemory<byte>> Data { get; } = [];

        public static FrameParts Read(ReadOnlySpan<byte> control, byte[] header)
        {
            var width = BinaryPrimitives.ReadUInt32BigEndian(control[4..]);
            var height = BinaryPrimitives.ReadUInt32BigEndian(control[8..]);
            var x = BinaryPrimitives.ReadUInt32BigEndian(control[12..]);
            var y = BinaryPrimitives.ReadUInt32BigEndian(control[16..]);
            var canvasWidth = BinaryPrimitives.ReadUInt32BigEndian(header);
            var canvasHeight = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
            if (width == 0 || height == 0 || (ulong)x + width > canvasWidth || (ulong)y + height > canvasHeight)
                throw new InvalidDataException("A frame lies outside the canvas.");

            var dispose = control[24];
            var blend = control[25];
            if (dispose > DisposePrevious || blend > BlendOver)
                throw new InvalidDataException("A frame names an unknown dispose or blend rule.");

            int numerator = BinaryPrimitives.ReadUInt16BigEndian(control[20..]);
            int denominator = BinaryPrimitives.ReadUInt16BigEndian(control[22..]);
            var milliseconds = numerator * 1000L / (denominator == 0 ? 100 : denominator);
            return new FrameParts((int)x, (int)y, (int)width, (int)height, TimeSpan.FromMilliseconds(milliseconds), dispose, blend);
        }

        public Frame ToFrame(byte[] header, List<byte[]> shared)
        {
            using var png = new MemoryStream();
            png.Write(Signature);

            var frameHeader = (byte[])header.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(frameHeader, (uint)Width);
            BinaryPrimitives.WriteUInt32BigEndian(frameHeader.AsSpan(4), (uint)Height);
            WriteChunk(png, "IHDR"u8, frameHeader);

            foreach (var chunk in shared)
                png.Write(chunk);

            var total = Data.Sum(part => part.Length);
            var pixels = new byte[total];
            var offset = 0;
            foreach (var part in Data)
            {
                part.Span.CopyTo(pixels.AsSpan(offset));
                offset += part.Length;
            }

            WriteChunk(png, "IDAT"u8, pixels);
            WriteChunk(png, "IEND"u8, []);
            return new Frame(X, Y, Width, Height, Delay, Dispose, Blend, png.ToArray());
        }

        private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
        {
            Span<byte> number = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(number, (uint)data.Length);
            stream.Write(number);

            var content = new byte[4 + data.Length];
            type.CopyTo(content);
            data.CopyTo(content.AsSpan(4));
            stream.Write(content);
            BinaryPrimitives.WriteUInt32BigEndian(number, Crc32Checksum.Compute(content));
            stream.Write(number);
        }
    }
}
