using System.Buffers.Binary;
using System.IO;
using ImageMagick;

namespace Images.Services;

/// <summary>
/// The JPEG preview a camera stores in its RAW files, read from a header ping instead of decoding
/// the sensor data. LibRaw picks the largest preview the file carries, except in Canon CR3 files,
/// whose JPEGs are measured here from their own headers instead.
/// </summary>
internal static class RawEmbeddedPreview
{
    private const int MaxBoxes = 512;
    private const int MaxJpegSegments = 64;
    private const long MaxJpegBytes = 64L * 1024 * 1024;

    // The CR3 box holding the CMT metadata and the THMB thumbnail, and the one holding PRVW.
    private static ReadOnlySpan<byte> CanonUuid => [0x85, 0xC0, 0xB6, 0x87, 0x82, 0x0F, 0x11, 0xE0, 0x81, 0x11, 0xF4, 0xCE, 0x46, 0x2B, 0x6A, 0x48];
    private static ReadOnlySpan<byte> PreviewUuid => [0xEA, 0xF4, 0x2B, 0x5E, 0x1C, 0x98, 0x4B, 0x88, 0xB9, 0xFB, 0xB7, 0xDC, 0x40, 0x6E, 0x4D, 0x16];

    /// <summary>
    /// The preview, upright, when its long edge is at least <paramref name="minEdge"/>; otherwise
    /// null. With <paramref name="orSmaller"/>, a smaller preview comes back at its own size.
    /// </summary>
    public static MagickImage? TryRead(string path, int minEdge, bool orSmaller = false)
    {
        if (!ImageLoader.IsRawExtension(path))
            return null;

        try
        {
            // A CR3's JPEGs are read from its own boxes, so a file LibRaw can't open (from a camera
            // newer than it) still shows the camera's preview. LibRaw then only gives the turn.
            var cr3 = TryReadCr3Jpeg(path, minEdge);
            using var raw = cr3 is null ? PingRaw(path) : TryPingRaw(path);
            var jpeg = cr3 ?? raw?.GetProfile("dng:thumbnail")?.ToByteArray();
            return jpeg is { Length: > 0 } ? FromJpeg(jpeg, raw?.Orientation ?? Orientation.Undefined, minEdge, orSmaller) : null;
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    private static MagickImage PingRaw(string path)
    {
        var settings = new MagickReadSettings();
        settings.SetDefine(MagickFormat.Dng, "read-thumbnail", "true");
        return MagickSafeReader.Ping(path, settings);
    }

    private static MagickImage? TryPingRaw(string path)
    {
        try
        {
            return PingRaw(path);
        }
        catch (MagickException)
        {
            // The preview is shown the way the camera stored it.
            return null;
        }
    }

    internal static MagickImage? FromJpeg(byte[] jpeg, Orientation rawOrientation, int minEdge, bool orSmaller = false)
    {
        // A preview smaller than the tile isn't used. Checked from the header first, because the
        // size hint below makes libjpeg scale a small picture up as readily as a large one down.
        long width, height;
        using (var stream = new MemoryStream(jpeg, writable: false))
        using (var header = MagickSafeReader.Ping(stream, ".jpg"))
        {
            (width, height) = (header.Width, header.Height);
            var longEdge = (int)Math.Max(width, height);
            if (longEdge < minEdge)
            {
                if (!orSmaller)
                    return null;
                minEdge = longEdge;
            }
        }

        // Most cameras store a full-size preview; libjpeg can decode it at a fraction of its size
        // that still covers the tile, which is most of the time saved. The hint is the preview's own
        // shape with the long edge at minEdge: libjpeg meets both sides, so a square one would enlarge
        // the short side of a preview that is already small enough.
        var settings = new MagickReadSettings();
        var longSide = Math.Max(width, height);
        if (longSide > minEdge)
        {
            var hintWidth = (width * minEdge + longSide - 1) / longSide;
            var hintHeight = (height * minEdge + longSide - 1) / longSide;
            settings.SetDefine(MagickFormat.Jpeg, "size", $"{hintWidth}x{hintHeight}");
        }
        var preview = MagickSafeReader.Read(jpeg, ".jpg", settings);
        try
        {
            // Cameras store the preview the way the sensor faced, like the RAW data, unless the
            // preview carries a turn of its own.
            if (preview.Orientation is Orientation.Undefined or Orientation.TopLeft &&
                rawOrientation is not (Orientation.Undefined or Orientation.TopLeft))
                preview.Orientation = rawOrientation;
            preview.AutoOrient();

            if (Math.Max(preview.Width, preview.Height) >= minEdge)
                return preview;
        }
        catch
        {
            preview.Dispose();
            throw;
        }

        preview.Dispose();
        return null;
    }

    private static byte[]? TryReadCr3Jpeg(string path, int minEdge)
    {
        if (!path.EndsWith(".cr3", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            using var stream = MagickSafeReader.OpenSharedRead(path, FileOptions.RandomAccess);
            return ReadCr3Jpeg(stream, minEdge);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // LibRaw's own pick is used instead.
            return null;
        }
    }

    /// <summary>
    /// The JPEG to use from a Canon CR3: the smallest whose long edge reaches
    /// <paramref name="minEdge"/>, or the largest when none does. A CR3 carries a small THMB, a
    /// PRVW of about 1620x1080 and a full-size JPEG as its first track. LibRaw reports that last
    /// one as 0x0 and so prefers PRVW, which is why each size here comes from the JPEG's own frame
    /// header (V140-295). Null when the file holds no JPEG this can read.
    /// </summary>
    internal static byte[]? ReadCr3Jpeg(Stream stream, int minEdge)
    {
        var found = new List<(long Offset, long Length)>();
        var budget = MaxBoxes;
        Walk(stream, 0, stream.Length, 0, found, ref budget);

        (long Offset, long Length, int Edge)? best = null;
        foreach (var (offset, length) in found)
        {
            if (length > MaxJpegBytes || JpegSize(stream, offset, length) is not { } size)
                continue;
            var edge = Math.Max(size.Width, size.Height);
            var better = best is not { } current ||
                         (current.Edge < minEdge ? edge > current.Edge : edge >= minEdge && edge < current.Edge);
            if (better)
                best = (offset, length, edge);
        }

        if (best is not { } chosen)
            return null;
        var jpeg = new byte[chosen.Length];
        stream.Position = chosen.Offset;
        stream.ReadExactly(jpeg);
        return jpeg;
    }

    // The ISO base media boxes of a CR3, collecting each JPEG's place: THMB and PRVW hold one after
    // a short header of their own, and each track's sample table points at its first sample.
    private static void Walk(Stream stream, long start, long end, int depth, List<(long, long)> found, ref int budget)
    {
        Span<byte> header = stackalloc byte[16];
        var at = start;
        while (at <= end - 8 && budget-- > 0)
        {
            stream.Position = at;
            stream.ReadExactly(header[..8]);
            var size = (long)BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = System.Text.Encoding.ASCII.GetString(header[4..8]);
            var body = at + 8;
            if (size == 1)
            {
                stream.ReadExactly(header[..8]);
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header);
                body += 8;
            }
            else if (size == 0)
            {
                size = end - at;
            }

            if (size < body - at || size > end - at)
                return;
            var next = at + size;
            switch (type)
            {
                case "moov" or "trak" or "mdia" or "minf" when depth < 4:
                    Walk(stream, body, next, depth + 1, found, ref budget);
                    break;
                case "stbl":
                    if (FirstSample(stream, body, next, ref budget) is { } sample)
                        found.Add(sample);
                    break;
                case "uuid" when next - body >= 16:
                    stream.ReadExactly(header);
                    if (depth == 1 && header.SequenceEqual(CanonUuid))
                        Walk(stream, body + 16, next, depth + 1, found, ref budget);
                    else if (depth == 0 && header.SequenceEqual(PreviewUuid))
                        Walk(stream, body + 24, next, depth + 1, found, ref budget);
                    break;
                case "THMB" or "PRVW":
                    if (FindJpegStart(stream, body, next) is { } jpeg)
                        found.Add((jpeg, next - jpeg));
                    break;
            }

            at = next;
        }
    }

    // A track's first sample, from its sample sizes (stsz) and chunk offsets (stco or co64).
    private static (long Offset, long Length)? FirstSample(Stream stream, long start, long end, ref int budget)
    {
        Span<byte> buffer = stackalloc byte[16];
        long? offset = null, length = null;
        var at = start;
        while (at <= end - 8 && budget-- > 0)
        {
            stream.Position = at;
            stream.ReadExactly(buffer[..8]);
            var size = (long)BinaryPrimitives.ReadUInt32BigEndian(buffer);
            if (size < 8 || size > end - at)
                return null;
            var type = System.Text.Encoding.ASCII.GetString(buffer[4..8]);
            if (type is "stsz" or "stco" or "co64" && size >= 20)
            {
                // Version and flags, then the sample size, the count and the first size (stsz),
                // or the count and the first offset (stco, co64).
                var fields = buffer[..(int)Math.Min(buffer.Length, size - 8)];
                stream.ReadExactly(fields);
                var second = BinaryPrimitives.ReadUInt32BigEndian(fields[4..]);
                switch (type)
                {
                    case "stsz" when second > 0:
                        length = second;
                        break;
                    case "stsz" when fields.Length >= 16 && BinaryPrimitives.ReadUInt32BigEndian(fields[8..]) > 0:
                        length = BinaryPrimitives.ReadUInt32BigEndian(fields[12..]);
                        break;
                    case "stco" when second > 0:
                        offset = BinaryPrimitives.ReadUInt32BigEndian(fields[8..]);
                        break;
                    case "co64" when second > 0 && fields.Length >= 16:
                        offset = (long)BinaryPrimitives.ReadUInt64BigEndian(fields[8..]);
                        break;
                }
            }

            at += size;
        }

        return offset is { } o && length is { } l && o > 0 && l > 0 && o <= stream.Length - l ? (o, l) : null;
    }

    private static long? FindJpegStart(Stream stream, long start, long end)
    {
        Span<byte> head = stackalloc byte[32];
        var length = (int)Math.Min(head.Length, end - start);
        if (length < 3)
            return null;
        stream.Position = start;
        var read = stream.ReadAtLeast(head[..length], length, throwOnEndOfStream: false);
        var index = head[..read].IndexOf((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]);
        return index < 0 ? null : start + index;
    }

    // Width and height from the JPEG's frame header, walking its segments from the start marker.
    private static (int Width, int Height)? JpegSize(Stream stream, long offset, long length)
    {
        Span<byte> segment = stackalloc byte[9];
        var end = offset + length;
        stream.Position = offset;
        if (length < 11 || stream.ReadAtLeast(segment[..2], 2, throwOnEndOfStream: false) < 2 ||
            segment[0] != 0xFF || segment[1] != 0xD8)
            return null;

        var at = offset + 2;
        for (var count = 0; count < MaxJpegSegments && at <= end - segment.Length; count++)
        {
            stream.Position = at;
            stream.ReadExactly(segment);
            if (segment[0] != 0xFF)
                return null;
            var marker = segment[1];
            if (marker == 0xFF)
            {
                at++;
                continue;
            }

            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                var height = BinaryPrimitives.ReadUInt16BigEndian(segment[5..]);
                var width = BinaryPrimitives.ReadUInt16BigEndian(segment[7..]);
                return width > 0 && height > 0 ? (width, height) : null;
            }

            if (marker is 0xD9 or 0xDA)
                return null;
            at += 2 + BinaryPrimitives.ReadUInt16BigEndian(segment[2..]);
        }

        return null;
    }
}
