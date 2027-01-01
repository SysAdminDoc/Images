using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

/// <summary>
/// Carries the metadata that the codec loses. It doesn't read the color profile, EXIF or XMP of an
/// animated WebP, the compressed XMP of a PNG, most tags of a TIFF or RAW file or any of a JPEG
/// 2000 file, and it garbles the XMP of a GIF, so an edit would drop them and "remove location"
/// would call a file clean that isn't. In a PNG it writes XMP in a form that only ImageMagick
/// reads, and next to an sRGB profile none at all.
/// </summary>
internal static class CodecMetadata
{
    private const string GarbledGifXmp = "gif:XMP DataXMP";
    private const int PngHeaderLength = 33;
    private const int MaxJpegSegmentBytes = 65533;

    private static ReadOnlySpan<byte> ExifPrefix => "Exif\0\0"u8;

    private static ReadOnlySpan<byte> XmpNamespace => "http://ns.adobe.com/xap/1.0/\0"u8;

    private static ReadOnlySpan<byte> PngXmpKeyword => "XML:com.adobe.xmp\0"u8;

    private static readonly byte[] GifXmpStart = [0x21, 0xFF, 0x0B, .. "XMP DataXMP"u8];

    // GIF readers that don't know XMP see its text as data blocks of odd lengths. This run of
    // falling lengths leads them to the closing zero from wherever they land in it.
    private static readonly byte[] GifXmpEnd =
        [0x01, .. Enumerable.Range(0, 256).Select(i => (byte)(255 - i)), 0x00];

    // How a JPEG 2000 file names its metadata boxes. The first name of each kind is the one to write.
    private static readonly (string Profile, byte[] Id)[] Jp2Boxes =
    [
        ("exif", [.. "JpgTiffExif->JP2"u8]),
        ("exif", Convert.FromHexString("0537CDAB9D0C4431A72AFA561F2A113E")),
        ("xmp", Convert.FromHexString("BE7ACFCB97A942E89C71999491E3AFAC")),
        ("iptc", Convert.FromHexString("33C7A4D2B81D4723A0BAF1A3E097AD38")),
        ("iptc", Convert.FromHexString("09A14E97C0B442E0BEBF36DF6F0CE36F"))
    ];

    /// <summary>
    /// Puts the file's own metadata on its frames. <paramref name="firstPage"/> says which page of
    /// the file the first frame is.
    /// </summary>
    public static void Restore(string path, IList<IMagickImage<float>> frames, int firstPage = 0)
    {
        if (SupportedImageFormats.IsRawExtension(Path.GetExtension(path)))
        {
            if (!frames[0].HasProfile("exif") && ReadRawExif(path) is { Length: > 0 } exif)
                frames[0].SetProfile(CreateExif(exif));
            return;
        }

        switch (frames[0].Format)
        {
            case MagickFormat.Jpeg:
                RestoreJpeg(path, frames[0]);
                break;
            case MagickFormat.WebP:
                RestoreWebP(path, frames[0]);
                break;
            case MagickFormat.Gif or MagickFormat.Gif87:
                RestoreGif(path, frames);
                break;
            case MagickFormat.Png when !frames[0].HasProfile("xmp"):
                RestorePngXmp(path, frames[0]);
                break;
            case MagickFormat.Tiff or MagickFormat.Tiff64:
                RestoreTiff(path, frames, firstPage);
                break;
            case MagickFormat.Jp2:
                RestoreJp2(path, frames[0]);
                break;
        }
    }

    /// <summary>
    /// The EXIF data of a camera RAW file. It's empty when the file has none, and null when the
    /// file is damaged or a type whose tags can't be found.
    /// </summary>
    public static byte[]? ReadRawExif(string path)
    {
        try
        {
            using var stream = MagickSafeReader.OpenSharedRead(path);
            return TiffTags.ReadRaw(stream);
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>
    /// Runs <paramref name="write"/>, which writes the whole file, and sees to it that the metadata
    /// of the frames is all there. The stream has to be empty, readable and seekable.
    /// </summary>
    public static void Write(IList<IMagickImage<float>> frames, Stream stream, Action<Stream> write)
    {
        var first = frames[0];
        if (first.Format is MagickFormat.Jpeg or MagickFormat.Jpg or MagickFormat.Jpe or MagickFormat.Pjpeg)
        {
            FitIntoJpeg(first);
        }
        else
        {
            // Raw JPEG segments mean nothing in another format, and some writers would copy them.
            foreach (var frame in frames)
                RemoveProfiles(frame, name => name.StartsWith("app", StringComparison.OrdinalIgnoreCase));
        }

        if (first.Format == MagickFormat.Png)
        {
            WritePng(first, stream, write);
            return;
        }

        write(stream);
        switch (first.Format)
        {
            case MagickFormat.Gif or MagickFormat.Gif87 when first.GetProfile("xmp") is { } xmp:
                // The last byte closes the file, so the block goes in front of it.
                stream.Position = stream.Length - 1;
                stream.Write([.. GifXmpStart, .. xmp.ToByteArray(), .. GifXmpEnd, 0x3B]);
                break;
            case MagickFormat.Tiff or MagickFormat.Tif or MagickFormat.Tiff64 when frames.Any(frame => frame.HasProfile("exif")):
                TiffTags.Write(stream, frames.Select(frame => frame.GetProfile("exif")?.ToByteArray()).ToList());
                break;
            case MagickFormat.Jp2:
                WriteJp2Boxes(first, stream);
                break;
        }
    }

    /// <summary>
    /// The library finds no tags in EXIF data without the prefix that JPEG puts in front of it, and
    /// most other formats leave that out.
    /// </summary>
    public static ExifProfile CreateExif(byte[] data)
        => new(data.AsSpan().StartsWith(ExifPrefix) ? data : [.. ExifPrefix, .. data]);

    private static void RemoveProfiles(IMagickImage<float> image, Func<string, bool> isUnwanted)
    {
        foreach (var name in image.ProfileNames.Where(isUnwanted).ToList())
            image.RemoveProfile(name);
    }

    private static void RestoreJpeg(string path, IMagickImage<float> image)
    {
        RemoveProfiles(image, name => JpegMetadataSegments.DescribesAnotherPicture(name, image.GetProfile(name)?.ToByteArray() ?? []));

        using var stream = MagickSafeReader.OpenSharedRead(path);
        JpegMetadataSegments.RestoreExtendedXmp(stream, image);
    }

    /// <summary>The writer leaves out EXIF or XMP data that's too long for one JPEG segment.</summary>
    private static void FitIntoJpeg(IMagickImage<float> image)
    {
        if (image.GetProfile("exif")?.ToByteArray() is { Length: > MaxJpegSegmentBytes } exif)
            image.SetProfile(new ImageProfile("exif", TiffTags.Shrink(exif, MaxJpegSegmentBytes)));

        var maxLength = MaxJpegSegmentBytes - XmpNamespace.Length;
        if (image.GetProfile("xmp")?.ToByteArray() is { } xmp && xmp.Length > maxLength)
        {
            if (EditedMetadata.ShrinkXmp(xmp, maxLength) is { } shorter)
                image.SetProfile(new ImageProfile("xmp", shorter));
            else
                image.RemoveProfile("xmp");
        }
    }

    private static void RestoreTiff(string path, IList<IMagickImage<float>> frames, int firstPage)
    {
        using var stream = MagickSafeReader.OpenSharedRead(path);
        var pages = TiffTags.Read(stream);
        for (var i = 0; i < frames.Count && firstPage + i < pages.Count; i++)
        {
            if (pages[firstPage + i] is { Length: > 0 } exif)
                frames[i].SetProfile(new ImageProfile("exif", exif));
        }
    }

    /// <summary>True for a JPEG 2000 file with boxes that a rewrite would lose.</summary>
    public static bool HoldsUnknownJp2Boxes(Stream stream)
        => MediaBox.Read(stream, 0, stream.Length).Any(box => box.Type switch
        {
            "jP  " or "ftyp" or "jp2h" or "jp2c" or "free" => false,
            "uuid" => FindJp2Profile(stream, box) is null,
            _ => true
        });

    private static string? FindJp2Profile(Stream stream, MediaBox box)
    {
        var id = new byte[16];
        if (box.End - box.Start < id.Length)
            return null;

        stream.Position = box.Start;
        stream.ReadExactly(id);
        return Jp2Boxes.FirstOrDefault(known => known.Id.AsSpan().SequenceEqual(id)).Profile;
    }

    private static void RestoreJp2(string path, IMagickImage<float> image)
    {
        using var stream = MagickSafeReader.OpenSharedRead(path);
        foreach (var box in MediaBox.Read(stream, 0, stream.Length).Where(box => box.Type == "uuid"))
        {
            if (FindJp2Profile(stream, box) is not { } name || image.HasProfile(name))
                continue;

            var data = box.ReadContent(stream)[16..];
            if (data.Length > 0)
                image.SetProfile(name == "exif" ? CreateExif(data) : new ImageProfile(name, data));
        }
    }

    private static void WriteJp2Boxes(IMagickImage<float> image, Stream stream)
    {
        var picture = MediaBox.Read(stream, 0, stream.Length).FirstOrDefault(box => box.Type == "jp2c");
        if (picture.Type is null)
            return;

        var boxes = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        foreach (var (name, id) in Jp2Boxes.DistinctBy(known => known.Profile))
        {
            if (image.GetProfile(name)?.ToByteArray() is not { Length: > 0 } data)
                continue;
            if (data.AsSpan().StartsWith(ExifPrefix))
                data = data[ExifPrefix.Length..];

            BinaryPrimitives.WriteInt32BigEndian(length, 8 + id.Length + data.Length);
            boxes.Write(length);
            boxes.Write("uuid"u8);
            boxes.Write(id);
            boxes.Write(data);
        }

        Insert(stream, picture.HeaderStart, boxes.ToArray());
    }

    private static void WritePng(IMagickImage<float> image, Stream stream, Action<Stream> write)
    {
        // The reader lists every EXIF and XMP value a second time as text, and the writer would store
        // those as readable text next to the real ones, location included.
        foreach (var name in image.AttributeNames.Where(name => name.Contains(':')).ToList())
            image.RemoveAttribute(name);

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
                    throw new InvalidOperationException(Strings.CodecMetadataPngTooLarge);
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
                frame.SetProfile(name == "exif" ? CreateExif(data) : new ImageProfile(name, data));
            }

            stream.Position = next;
        }
    }

    private static void RestoreGif(string path, IList<IMagickImage<float>> frames)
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
        ClearInheritedTiming(file, frames);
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

    /// <summary>
    /// A frame without a control block has no delay and stays in place. The codec hands it the
    /// values of the frame before it instead.
    /// </summary>
    private static void ClearInheritedTiming(ReadOnlySpan<byte> gif, IList<IMagickImage<float>> frames)
    {
        if (gif.Length < 13)
            return;

        var position = 13 + GetGifPaletteLength(gif[10]);
        var hasControlBlock = false;
        for (var frame = 0; frame < frames.Count && position + 1 < gif.Length;)
        {
            if (gif[position] == 0x21)
            {
                hasControlBlock |= gif[position + 1] == 0xF9;
                position += 2;
            }
            else if (gif[position] == 0x2C && position + 10 < gif.Length)
            {
                if (!hasControlBlock)
                {
                    frames[frame].AnimationDelay = 0;
                    frames[frame].GifDisposeMethod = GifDisposeMethod.Undefined;
                }

                frame++;
                hasControlBlock = false;
                position += 11 + GetGifPaletteLength(gif[position + 9]);
            }
            else
            {
                return;
            }

            // Data blocks follow, each behind its length. An empty one ends them.
            while (position < gif.Length && gif[position] != 0)
                position += gif[position] + 1;
            position++;
        }
    }

    private static int GetGifPaletteLength(byte flags) => (flags & 0x80) == 0 ? 0 : 3 << ((flags & 7) + 1);
}
