using System.Buffers.Binary;
using System.IO;

namespace Images.Services;

/// <summary>
/// Adds EXIF and XMP to a finished WebP file by rewriting its RIFF container. The compressed picture
/// is copied as it is. cwebp can't do this itself on Windows: it reads its input through Windows
/// Imaging Component, which hands it only the colour profile.
/// </summary>
internal static class WebPMetadata
{
    private const byte AlphaFlag = 0x10;
    private const byte ExifFlag = 0x08;
    private const byte XmpFlag = 0x04;
    private const int HeaderLength = 12;
    private const int ExtendedHeaderLength = 10;

    private readonly record struct Chunk(string Name, int Offset, int Length);

    /// <summary>
    /// Returns <paramref name="webp"/> with the given EXIF and XMP in it, or the same array when
    /// there is neither. A block that is given replaces the one already in the file.
    /// </summary>
    internal static byte[] Add(byte[] webp, byte[]? exif, byte[]? xmp)
    {
        ArgumentNullException.ThrowIfNull(webp);
        var newExif = TiffPart(exif);
        var newXmp = xmp ?? [];
        if (newExif.Length == 0 && newXmp.Length == 0)
            return webp;

        var chunks = ReadChunks(webp);
        var header = ExtendedHeader(webp, chunks[0]);
        if (newExif.Length > 0)
            header[0] |= ExifFlag;
        if (newXmp.Length > 0)
            header[0] |= XmpFlag;

        var oldExif = chunks.FirstOrDefault(chunk => chunk.Name == "EXIF");
        var oldXmp = chunks.FirstOrDefault(chunk => chunk.Name == "XMP ");
        var lastPicture = chunks.FindLastIndex(chunk => chunk.Name is "VP8 " or "VP8L" or "ALPH" or "ANMF");

        using var output = new MemoryStream(webp.Length + newExif.Length + newXmp.Length + 64);
        output.Write("RIFF\0\0\0\0WEBP"u8);
        WriteChunk(output, "VP8X", header);
        for (var index = 0; index < chunks.Count; index++)
        {
            var chunk = chunks[index];
            if (chunk.Name is not ("VP8X" or "EXIF" or "XMP "))
                WriteChunk(output, chunk.Name, webp.AsSpan(chunk.Offset, chunk.Length));

            // The container wants EXIF and then XMP straight after the picture.
            if (index != lastPicture)
                continue;
            if (newExif.Length > 0)
                WriteChunk(output, "EXIF", newExif);
            else if (oldExif.Name is not null)
                WriteChunk(output, "EXIF", webp.AsSpan(oldExif.Offset, oldExif.Length));
            if (newXmp.Length > 0)
                WriteChunk(output, "XMP ", newXmp);
            else if (oldXmp.Name is not null)
                WriteChunk(output, "XMP ", webp.AsSpan(oldXmp.Offset, oldXmp.Length));
        }

        if (output.Length - 8 > uint.MaxValue)
            throw new InvalidOperationException("The WebP file would be larger than the format allows once its metadata is added.");

        var bytes = output.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)(bytes.Length - 8));
        return bytes;
    }

    private static List<Chunk> ReadChunks(byte[] webp)
    {
        if (webp.Length < HeaderLength || !webp.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !webp.AsSpan(8, 4).SequenceEqual("WEBP"u8))
            throw new InvalidOperationException("The encoder's output is not a WebP file, so its metadata could not be added.");

        var end = 8 + (long)BinaryPrimitives.ReadUInt32LittleEndian(webp.AsSpan(4));
        if (end > webp.Length)
            throw new InvalidOperationException("The WebP file is cut short, so its metadata could not be added.");

        var chunks = new List<Chunk>();
        long position = HeaderLength;
        while (position + 8 <= end)
        {
            var at = (int)position;
            var name = System.Text.Encoding.ASCII.GetString(webp, at, 4);
            var length = (long)BinaryPrimitives.ReadUInt32LittleEndian(webp.AsSpan(at + 4));
            if (position + 8 + length > end)
                throw new InvalidOperationException("The WebP file is cut short, so its metadata could not be added.");

            chunks.Add(new Chunk(name, at + 8, (int)length));
            position += 8 + length + (length & 1);
        }

        if (chunks.Count == 0 || chunks.FindLastIndex(chunk => chunk.Name is "VP8 " or "VP8L" or "ANMF") < 0)
            throw new InvalidOperationException("The WebP file holds no picture, so its metadata could not be added.");
        return chunks;
    }

    /// <summary>The file's VP8X header, or a new one built from the picture when the file has none.</summary>
    private static byte[] ExtendedHeader(byte[] webp, Chunk first)
    {
        var header = new byte[ExtendedHeaderLength];
        var data = webp.AsSpan(first.Offset, first.Length);
        int width, height;
        switch (first.Name)
        {
            case "VP8X" when data.Length >= ExtendedHeaderLength:
                data[..ExtendedHeaderLength].CopyTo(header);
                return header;
            // Lossy: a 3-byte frame tag, the start code 9D 01 2A, then 14-bit width and height.
            case "VP8 " when data.Length >= 10 && data[3] == 0x9D && data[4] == 0x01 && data[5] == 0x2A:
                width = BinaryPrimitives.ReadUInt16LittleEndian(data[6..]) & 0x3FFF;
                height = BinaryPrimitives.ReadUInt16LittleEndian(data[8..]) & 0x3FFF;
                break;
            // Lossless: the signature 2F, then width - 1 and height - 1 in 14 bits each and an alpha bit.
            case "VP8L" when data.Length >= 5 && data[0] == 0x2F:
                var bits = BinaryPrimitives.ReadUInt32LittleEndian(data[1..]);
                width = (int)(bits & 0x3FFF) + 1;
                height = (int)((bits >> 14) & 0x3FFF) + 1;
                if (((bits >> 28) & 1) != 0)
                    header[0] |= AlphaFlag;
                break;
            default:
                throw new InvalidOperationException("The WebP file starts with a block Images doesn't know, so its metadata could not be added.");
        }

        if (width < 1 || height < 1)
            throw new InvalidOperationException("The WebP file gives no picture size, so its metadata could not be added.");

        WriteUInt24(header.AsSpan(4), width - 1);
        WriteUInt24(header.AsSpan(7), height - 1);
        return header;
    }

    // WebP stores EXIF from the TIFF header on, without the "Exif\0\0" marker that JPEG puts first.
    private static byte[] TiffPart(byte[]? exif)
    {
        if (exif is null)
            return [];
        return exif.AsSpan().StartsWith("Exif\0\0"u8) ? exif[6..] : exif;
    }

    private static void WriteChunk(Stream output, string name, ReadOnlySpan<byte> data)
    {
        Span<byte> head = stackalloc byte[8];
        System.Text.Encoding.ASCII.GetBytes(name, head);
        BinaryPrimitives.WriteUInt32LittleEndian(head[4..], (uint)data.Length);
        output.Write(head);
        output.Write(data);
        if ((data.Length & 1) != 0)
            output.WriteByte(0);
    }

    private static void WriteUInt24(Span<byte> target, int value)
    {
        target[0] = (byte)value;
        target[1] = (byte)(value >> 8);
        target[2] = (byte)(value >> 16);
    }
}
