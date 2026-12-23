using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using ImageMagick;
using ImageMagick.Formats;
using Images.Services;

namespace Images.Tests;

/// <summary>Small animated and multi-page files that carry a location and a rating.</summary>
internal static class MultiFrameSamples
{
    private const string LocationXmp =
        """
        <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#"><rdf:Description rdf:about="" xmlns:exif="http://ns.adobe.com/exif/1.0/" xmlns:xmp="http://ns.adobe.com/xap/1.0/" xmp:Rating="4" exif:GPSLatitude="27,20.5N" exif:GPSLongitude="82,31.2W"/></rdf:RDF></x:xmpmeta>
        """;

    /// <summary>Everything about the file that an edit in place has to leave alone.</summary>
    public sealed record Timeline(int Count, string Delays, uint Loops);

    /// <summary>Writes an animated GIF or WebP, or a 4-page TIFF, depending on the extension.</summary>
    public static string Write(string folder, string name, CompressionMethod tiffCompression = CompressionMethod.LZW)
    {
        var path = Path.Combine(folder, name);
        using var frames = new MagickImageCollection();
        var isTiff = Path.GetExtension(name) == ".tif";
        for (var i = 0; i < (isTiff ? 4 : 5); i++)
        {
            // The last two animation frames look the same, which some optimizers merge into one.
            var frame = Frame(isTiff ? i : Math.Min(i, 3));
            frame.SetProfile(new XmpProfile(Encoding.UTF8.GetBytes(LocationXmp)));
            frame.AnimationTicksPerSecond = name.EndsWith(".webp", StringComparison.Ordinal) ? 1000 : 100;
            frame.AnimationDelay = (uint)((7 + i * 3) * frame.AnimationTicksPerSecond / 100);
            frame.AnimationIterations = 3;
            if (tiffCompression == CompressionMethod.Group4)
                frame.ColorType = ColorType.Bilevel;
            frame.Settings.Compression = tiffCompression;
            frames.Add(frame);
        }

        using var stream = File.Create(path);
        if (name.EndsWith(".webp", StringComparison.Ordinal))
            frames.Write(stream, new WebPWriteDefines { Lossless = true });
        else
            frames.Write(stream, isTiff ? MagickFormat.Tiff : MagickFormat.Gif);
        stream.Close();
        if (!isTiff && !name.EndsWith(".webp", StringComparison.Ordinal))
            AddGifXmp(path);
        return path;
    }

    /// <summary>Adds an XMP block the way Adobe's programs do: right after the color table, as bare text.</summary>
    public static void AddGifXmp(string path)
    {
        var gif = File.ReadAllBytes(path);
        var afterColorTable = 13 + ((gif[10] & 0x80) == 0 ? 0 : 3 * (2 << (gif[10] & 7)));
        var block = new List<byte> { 0x21, 0xFF, 0x0B };
        block.AddRange("XMP DataXMP"u8);
        block.AddRange(Encoding.UTF8.GetBytes(LocationXmp));
        block.Add(0x01);
        for (var i = 255; i >= 0; i--)
            block.Add((byte)i);
        block.Add(0x00);
        File.WriteAllBytes(path, [.. gif[..afterColorTable], .. block, .. gif[afterColorTable..]]);
    }

    /// <summary>A PNG whose XMP is stored the way the XMP standard asks for, packed or plain.</summary>
    public static string WritePngWithXmp(string folder, string name, bool packed, bool behindPixels)
    {
        using var frame = Frame(0);
        var png = frame.ToByteArray(MagickFormat.Png);
        var text = Encoding.UTF8.GetBytes(LocationXmp);
        if (packed)
        {
            using var buffer = new MemoryStream();
            using (var zlib = new ZLibStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
                zlib.Write(text);
            text = buffer.ToArray();
        }

        // Keyword, packed or not, method, language, keyword in that language.
        byte[] content = [.. "iTXtXML:com.adobe.xmp\0"u8, packed ? (byte)1 : (byte)0, 0, .. "en\0XMP\0"u8, .. text];
        var chunk = new byte[content.Length + 8];
        BinaryPrimitives.WriteInt32BigEndian(chunk, content.Length - 4);
        content.CopyTo(chunk, 4);
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(chunk.Length - 4), Crc32Checksum.Compute(content));

        var at = behindPixels ? png.Length - 12 : 8 + 25;
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, [.. png[..at], .. chunk, .. png[at..]]);
        return path;
    }

    /// <summary>A PNG with the chunk that marks it as animated. Other readers show it as a still.</summary>
    public static string WriteAnimatedPng(string folder, string name)
    {
        using var frame = Frame(0);
        frame.SetProfile(new XmpProfile(Encoding.UTF8.GetBytes(LocationXmp)));
        var png = frame.ToByteArray(MagickFormat.Png);
        const int afterHeaderChunk = 8 + 25;
        byte[] control = [0, 0, 0, 8, (byte)'a', (byte)'c', (byte)'T', (byte)'L', 0, 0, 0, 2, 0, 0, 0, 0, 0xF3, 0x8D, 0x93, 0x70];
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, [.. png[..afterHeaderChunk], .. control, .. png[afterHeaderChunk..]]);
        return path;
    }

    /// <summary>A flat gray TIFF with the private tag that Photoshop stores layers in.</summary>
    public static string WriteLayeredTiff(string folder, string name)
    {
        (ushort Tag, ushort Type, uint Value)[] entries =
        [
            (256, 4, 4), (257, 4, 4), (258, 3, 8), (259, 3, 1), (262, 3, 1),
            (273, 4, 8), (277, 3, 1), (278, 4, 4), (279, 4, 16), (37724, 7, 0)
        ];
        var bytes = new byte[8 + 16 + 2 + entries.Length * 12 + 4];
        bytes[0] = bytes[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 24);
        bytes.AsSpan(8, 16).Fill(0x80);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(24), (ushort)entries.Length);
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = bytes.AsSpan(26 + i * 12);
            BinaryPrimitives.WriteUInt16LittleEndian(entry, entries[i].Tag);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[2..], entries[i].Type);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], entries[i].Tag == 37724 ? 4u : 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], entries[i].Value);
        }

        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public static Timeline ReadTimeline(string path)
    {
        using var frames = MagickSafeReader.ReadCollection(path);
        return new Timeline(
            frames.Count,
            string.Join(",", frames.Select(frame => frame.AnimationDelay * 1000 / Math.Max(1, frame.AnimationTicksPerSecond))),
            frames[0].AnimationIterations);
    }

    /// <summary>Every frame as a finished picture, the way a viewer would show it.</summary>
    public static MagickImageCollection ReadPictures(string path)
    {
        var frames = MagickSafeReader.ReadCollection(path);
        if (Path.GetExtension(path) != ".tif")
            MagickSafeReader.Coalesce(frames);
        return frames;
    }

    public static void AssertSamePictures(MagickImageCollection expected, MagickImageCollection actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal((expected[i].Width, expected[i].Height), (actual[i].Width, actual[i].Height));
            Assert.Equal(0, OnBlue(expected[i]).Compare(OnBlue(actual[i]), ErrorMetric.RootMeanSquared), 3);
        }
    }

    // The codec can't see the XMP of an animation, so these look at the bytes of the file.
    public static bool HasLocation(string path) => Contains(path, "GPSLatitude");

    public static bool HasRating(string path) => Contains(path, "Rating=\"4\"");

    private static bool Contains(string path, string text)
        => File.ReadAllBytes(path).AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0;

    // Clear pixels can hold any color, so compare what shows on a background.
    private static MagickImage OnBlue(IMagickImage<float> picture)
    {
        var flat = new MagickImage(MagickColors.Blue, picture.Width, picture.Height);
        flat.Composite(picture, 0, 0, CompositeOperator.Over);
        return flat;
    }

    private static MagickImage Frame(int index)
    {
        var frame = new MagickImage(MagickColors.White, 60, 40);
        using var mark = new MagickImage(MagickColors.Black, 12, 8);
        frame.Composite(mark, 4 + index * 9, 6 + index * 2, CompositeOperator.Over);
        return frame;
    }
}
