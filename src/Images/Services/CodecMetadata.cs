using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using ImageMagick;

namespace Images.Services;

/// <summary>
/// Carries the metadata that the codec loses. It doesn't read the color profile, EXIF or XMP of an
/// animated WebP or the compressed XMP of a PNG, and it garbles the XMP of a GIF, so an edit would
/// drop them and "remove location" would call a file clean that isn't. In a PNG it writes XMP in a
/// form that only ImageMagick reads, and next to an sRGB profile none at all.
/// </summary>
internal static class CodecMetadata
{
    private const string GarbledGifXmp = "gif:XMP DataXMP";
    private const int PngHeaderLength = 33;

    private static ReadOnlySpan<byte> PngXmpKeyword => "XML:com.adobe.xmp\0"u8;

    private static readonly byte[] GifXmpStart = [0x21, 0xFF, 0x0B, .. "XMP DataXMP"u8];

    // GIF readers that don't know XMP see its text as data blocks of odd lengths. This run of
    // falling lengths leads them to the closing zero from wherever they land in it.
    private static readonly byte[] GifXmpEnd =
        [0x01, .. Enumerable.Range(0, 256).Select(i => (byte)(255 - i)), 0x00];

    /// <summary>Puts the file's own metadata on its first frame.</summary>
    public static void Restore(string path, IList<IMagickImage<float>> frames)
    {
        if (frames[0].Format == MagickFormat.WebP)
            RestoreWebP(path, frames[0]);
        else if (frames[0].Format is MagickFormat.Gif or MagickFormat.Gif87)
            RestoreGifXmp(path, frames);
        else if (frames[0].Format == MagickFormat.Png && !frames[0].HasProfile("xmp"))
            RestorePngXmp(path, frames[0]);
    }

    /// <summary>
    /// Runs <paramref name="write"/>, which writes the whole file, and sees to it that the metadata
    /// of the first frame is all there. The stream has to be empty, readable and seekable.
    /// </summary>
    public static void Write(IMagickImage<float> firstFrame, Stream stream, Action<Stream> write)
    {
        if (firstFrame.Format == MagickFormat.Png)
        {
            WritePng(firstFrame, stream, write);
            return;
        }

        write(stream);
        if (firstFrame.Format is MagickFormat.Gif or MagickFormat.Gif87 && firstFrame.GetProfile("xmp") is { } xmp)
        {
            // The last byte closes the file, so the block goes in front of it.
            stream.Position = stream.Length - 1;
            stream.Write([.. GifXmpStart, .. xmp.ToByteArray(), .. GifXmpEnd, 0x3B]);
        }
    }

    private static void WritePng(IMagickImage<float> image, Stream stream, Action<Stream> write)
    {
        // Otherwise the codec swaps an sRGB profile for a one-byte mark and skips every other profile.
        image.Settings.SetDefine(MagickFormat.Png, "preserve-iCCP", true);
        if (image.GetProfile("xmp") is not { } xmp)
        {
            write(stream);
            return;
        }

        image.RemoveProfile("xmp");
        try
        {
            write(stream);
        }
        finally
        {
            image.SetProfile(xmp);
        }

        // Some programs don't look for XMP behind the pixels, so it goes right after the header.
        byte[] content = [.. "iTXt"u8, .. PngXmpKeyword, 0, 0, 0, 0, .. xmp.ToByteArray()];
        var chunk = new byte[content.Length + 8];
        BinaryPrimitives.WriteInt32BigEndian(chunk, content.Length - 4);
        content.CopyTo(chunk, 4);
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(chunk.Length - 4), Crc32Checksum.Compute(content));
        Insert(stream, PngHeaderLength, chunk);
    }

    private static void Insert(Stream stream, long position, byte[] bytes)
    {
        var block = new byte[1 << 20];
        for (var end = stream.Length; end > position;)
        {
            var size = (int)Math.Min(block.Length, end - position);
            end -= size;
            stream.Position = end;
            stream.ReadExactly(block, 0, size);
            stream.Position = end + bytes.Length;
            stream.Write(block, 0, size);
        }

        stream.Position = position;
        stream.Write(bytes);
    }

    private static void RestorePngXmp(string path, IMagickImage<float> image)
    {
        using var stream = MagickSafeReader.OpenSharedRead(path);
        Span<byte> chunk = stackalloc byte[8];
        stream.Position = 8;
        while (stream.ReadAtLeast(chunk, chunk.Length, throwOnEndOfStream: false) == chunk.Length)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(chunk);
            var next = stream.Position + size + 4;
            if (next > stream.Length)
                return;

            if (chunk[4..].SequenceEqual("iTXt"u8) && size <= BoundedXmlReader.MaxDocumentBytes)
            {
                var data = new byte[size];
                stream.ReadExactly(data);
                if (UnpackPngXmp(data) is { Length: > 0 } xmp)
                {
                    image.SetProfile(new ImageProfile("xmp", xmp));
                    return;
                }
            }

            stream.Position = next;
        }
    }

    private static byte[]? UnpackPngXmp(byte[] text)
    {
        if (!text.AsSpan().StartsWith((ReadOnlySpan<byte>)[.. PngXmpKeyword, 1, 0]))
            return null;

        // A language and a translated keyword come first. Both are usually empty.
        var start = PngXmpKeyword.Length + 2;
        for (var i = 0; i < 2; i++)
        {
            var length = text.AsSpan(start).IndexOf((byte)0);
            if (length < 0)
                return null;
            start += length + 1;
        }

        using var packed = new ZLibStream(new MemoryStream(text, start, text.Length - start), CompressionMode.Decompress);
        using var xmp = new MemoryStream();
        var buffer = new byte[81920];
        try
        {
            while (packed.Read(buffer) is var read and > 0)
            {
                if (xmp.Length + read > BoundedXmlReader.MaxDocumentBytes)
                    throw new InvalidOperationException("The metadata in this PNG is too large to read safely.");
                xmp.Write(buffer, 0, read);
            }
        }
        catch (InvalidDataException)
        {
            // Damaged data is unreadable for every other program too.
            return null;
        }

        return xmp.ToArray();
    }

    private static void RestoreWebP(string path, IMagickImage<float> frame)
    {
        using var stream = MagickSafeReader.OpenSharedRead(path);
        Span<byte> chunk = stackalloc byte[8];
        stream.Position = 12;
        while (stream.ReadAtLeast(chunk, chunk.Length, throwOnEndOfStream: false) == chunk.Length)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            var next = stream.Position + size + (size & 1);
            if (stream.Position + size > stream.Length)
                return;

            var type = chunk[..4];
            var name = type.SequenceEqual("ICCP"u8) ? "icc"
                : type.SequenceEqual("EXIF"u8) ? "exif"
                : type.SequenceEqual("XMP "u8) ? "xmp"
                : null;
            if (name is not null && size > 0 && !frame.HasProfile(name))
            {
                var data = new byte[size];
                stream.ReadExactly(data);
                frame.SetProfile(new ImageProfile(name, data));
            }

            stream.Position = next;
        }
    }

    private static void RestoreGifXmp(string path, IList<IMagickImage<float>> frames)
    {
        byte[]? xmp = null;
        foreach (var frame in frames)
        {
            // Right only for the rare file that stores its XMP in ordinary data blocks.
            xmp ??= frame.GetProfile(GarbledGifXmp)?.ToByteArray();
            frame.RemoveProfile(GarbledGifXmp);
        }

        using var stream = MagickSafeReader.OpenSharedRead(path);
        var file = new byte[stream.Length];
        stream.ReadExactly(file);
        var start = file.AsSpan().IndexOf(GifXmpStart);
        if (start >= 0)
        {
            var data = file.AsSpan(start + GifXmpStart.Length);
            var end = data.IndexOf(GifXmpEnd);
            if (end >= 0)
                xmp = data[..end].ToArray();
        }

        if (xmp is { Length: > 0 })
            frames[0].SetProfile(new ImageProfile("xmp", xmp));
    }
}
