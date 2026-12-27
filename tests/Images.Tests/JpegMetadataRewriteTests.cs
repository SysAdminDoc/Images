using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

/// <summary>Creator and copyright fields written into a JPEG: the picture and every other segment stay as they were.</summary>
public sealed class JpegMetadataRewriteTests
{
    private static readonly Dictionary<MetadataField, string> Creator = new() { [MetadataField.Creator] = "Ana Lima" };

    [Fact]
    public void Write_KeepsThePictureAndEveryOtherSegment()
    {
        using var temp = TestDirectory.Create();
        var path = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 64, 48);
        var before = File.ReadAllBytes(path);

        Assert.True(Writer(temp.Path).Write(path, Creator, "Template", "batch").Changed);

        var after = File.ReadAllBytes(path);
        Assert.Equal(PictureData(before), PictureData(after));
        Assert.Equal(Others(before), Others(after));
        // Thumbnails and settings in the Photoshop resources are kept; only the IPTC block grows.
        Assert.Equal(Kept(before), Kept(after));

        using var image = new MagickImage();
        image.Ping(path);
        Assert.Equal("A caption", image.GetIptcProfile()?.GetValue(IptcTag.Caption)?.Value);
        Assert.Equal("Ana Lima", image.GetIptcProfile()?.GetValue(IptcTag.Byline)?.Value);
        var xmp = MainXmp(after);
        Assert.Equal(["Ana Lima"], xmp.Descendants(MetadataFields.Dc + "creator").Descendants(MetadataFields.Rdf + "li").Select(item => item.Value));
        // What was there before is still there.
        Assert.Equal("4", xmp.Descendants(MetadataFields.Rdf + "Description").Attributes().First(attribute => attribute.Name.LocalName == "Rating").Value);
    }

    [Fact]
    public void Write_UpdatesPhotoshopsChecksumOfTheIptcBlock()
    {
        using var temp = TestDirectory.Create();
        byte[] block = [0x1C, 2, 120, 0, 9, .. "A caption"u8];
        var path = Path.Combine(temp.Path, "photo.jpg");
        File.WriteAllBytes(path, Jpeg((0xED, [.. "Photoshop 3.0\0"u8, .. Resource(1028, block), .. Resource(1061, MD5.HashData(block)), .. Resource(1037, [0, 0, 0, 120])])));

        Writer(temp.Path).Write(path, Creator, "Template", "batch");

        var resources = Resources(File.ReadAllBytes(path));
        var written = resources.Single(resource => resource.Id == 1028).Data;
        Assert.Equal(MD5.HashData(written), resources.Single(resource => resource.Id == 1061).Data);
        Assert.Equal([0, 0, 0, 120], resources.Single(resource => resource.Id == 1037).Data);
        Assert.Equal("Ana Lima", IptcRecords.Read(written)[MetadataField.Creator]);
    }

    [Fact]
    public void Write_MultiPictureJpeg_KeepsTheSecondPictureWhereTheIndexSaysItIs()
    {
        using var temp = TestDirectory.Create();
        using var gainMap = new MagickImage(MagickColors.Gray, 8, 8);
        var second = gainMap.ToByteArray(MagickFormat.Jpeg);
        // The IPTC block sits behind the index, so it growing moves the second picture.
        var photoshop = (Marker: (byte)0xED, Payload: (byte[])[.. "Photoshop 3.0\0"u8, .. Resource(1028, [0x1C, 2, 120, 0, 9, .. "A caption"u8])]);
        var first = Jpeg((0xE2, MultiPictureIndex(0, 0, (uint)second.Length)), photoshop);
        const int indexStart = 20 + 4 + 4;
        first = Jpeg((0xE2, MultiPictureIndex((uint)first.Length, (uint)(first.Length - indexStart), (uint)second.Length)), photoshop);
        var path = Path.Combine(temp.Path, "photo.jpg");
        File.WriteAllBytes(path, [.. first, .. second]);

        Writer(temp.Path).Write(path, Creator, "Template", "batch");

        var after = File.ReadAllBytes(path);
        var (marker, at) = SegmentsWithPositions(after).Single(segment => segment.Marker == 0xE2);
        var tiff = at + 4 + 4;
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(after.AsSpan(tiff + 50 + 16 + 8));
        Assert.True(after.Length > first.Length + second.Length);
        Assert.Equal(0xE2, marker);
        Assert.Equal(second, after[(tiff + (int)offset)..]);
        Assert.Equal(PictureData(first), PictureData(after)[..^second.Length]);
    }

    [Fact]
    public void Write_KeywordIntoAMultiPictureJpeg_KeepsTheMainPicturesLengthTrue()
    {
        using var temp = TestDirectory.Create();
        using var gainMap = new MagickImage(MagickColors.Gray, 8, 8);
        var second = gainMap.ToByteArray(MagickFormat.Jpeg);
        // A new XMP packet goes in front of the index and the IPTC block behind it grows.
        var photoshop = (Marker: (byte)0xED, Payload: (byte[])[.. "Photoshop 3.0\0"u8, .. Resource(1028, [0x1C, 2, 120, 0, 9, .. "A caption"u8])]);
        var first = Jpeg((0xE2, MultiPictureIndex(0, 0, (uint)second.Length)), photoshop);
        const int indexStart = 20 + 4 + 4;
        first = Jpeg((0xE2, MultiPictureIndex((uint)first.Length, (uint)(first.Length - indexStart), (uint)second.Length)), photoshop);
        var path = Path.Combine(temp.Path, "photo.jpg");
        File.WriteAllBytes(path, [.. first, .. second]);

        Assert.True(Writer(temp.Path).Write(path, new Dictionary<MetadataField, string> { [MetadataField.Keywords] = "harbor" }, "Template", "batch").Changed);

        var after = File.ReadAllBytes(path);
        Assert.Equal("harbor", MetadataWriteService.Read(path)[MetadataField.Keywords]);
        var tiff = SegmentsWithPositions(after).Single(segment => segment.Marker == 0xE2).At + 4 + 4;
        var entries = tiff + 50;
        var firstSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(after.AsSpan(entries + 4));
        var secondOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(after.AsSpan(entries + 16 + 8));
        Assert.True(firstSize > first.Length);
        Assert.Equal(after.Length - second.Length, firstSize);
        Assert.Equal([0xFF, 0xD9], after[(firstSize - 2)..firstSize]);
        // The first picture's offset stays 0, the start of the file.
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(after.AsSpan(entries + 8)));
        Assert.Equal([0xFF, 0xD8], after[..2]);
        Assert.Equal([0xFF, 0xD8], after[(tiff + secondOffset)..(tiff + secondOffset + 2)]);
        Assert.Equal(second, after[(tiff + secondOffset)..]);
    }

    [Fact]
    public void Write_LegacyIptcText_IsKeptAndTheBlockIsDeclaredUtf8()
    {
        using var temp = TestDirectory.Create();
        // Older programs wrote Latin-1 without saying so.
        byte[] block = [0x1C, 2, 80, 0, 4, (byte)'J', (byte)'o', (byte)'s', 0xE9, 0x1C, 2, 120, 0, 9, .. "A caption"u8];
        var path = Path.Combine(temp.Path, "photo.jpg");
        File.WriteAllBytes(path, Jpeg((0xED, [.. "Photoshop 3.0\0"u8, .. Resource(1028, block)])));

        Writer(temp.Path).Write(path, new Dictionary<MetadataField, string> { [MetadataField.Copyright] = "© 2026 José" }, "Template", "batch");

        var written = Resources(File.ReadAllBytes(path)).Single(resource => resource.Id == 1028).Data;
        var sets = IptcRecords.Parse(written);
        Assert.Contains(sets, set => set.Record == 1 && set.Number == 90 && set.Data.SequenceEqual(new byte[] { 0x1B, 0x25, 0x47 }));
        var values = IptcRecords.Read(written);
        Assert.Equal("José", values[MetadataField.Creator]);
        Assert.Equal("© 2026 José", values[MetadataField.Copyright]);
        using var image = new MagickImage();
        image.Ping(path);
        Assert.Equal("A caption", image.GetIptcProfile()?.GetValue(IptcTag.Caption)?.Value);
    }

    [Fact]
    public void Write_EmptyValue_RemovesTheFieldFromXmpAndIptc()
    {
        using var temp = TestDirectory.Create();
        var path = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 32, 32);
        var writer = Writer(temp.Path);
        writer.Write(path, new Dictionary<MetadataField, string> { [MetadataField.Creator] = "Ana Lima; Ben Ross", [MetadataField.Credit] = "Lima Photo" }, "Template", "one");

        writer.Write(path, new Dictionary<MetadataField, string> { [MetadataField.Creator] = "" }, "Template", "two");

        var values = MetadataWriteService.Read(path);
        Assert.False(values.ContainsKey(MetadataField.Creator));
        Assert.Equal("Lima Photo", values[MetadataField.Credit]);
        using var image = new MagickImage();
        image.Ping(path);
        Assert.Empty(image.GetIptcProfile()!.GetAllValues(IptcTag.Byline));
        Assert.Empty(MainXmp(File.ReadAllBytes(path)).Descendants(MetadataFields.Dc + "creator"));
    }

    [Fact]
    public void Write_SameValuesAgain_LeavesTheFileAlone()
    {
        using var temp = TestDirectory.Create();
        var path = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 32, 32);
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var writer = new MetadataWriteService(recovery, Backup(temp.Path));
        writer.Write(path, Creator, "Template", "one");
        var written = File.ReadAllBytes(path);

        Assert.False(writer.Write(path, Creator, "Template", "two").Changed);

        Assert.Equal(written, File.ReadAllBytes(path));
        Assert.Single(recovery.ListRecent());
    }

    internal static MetadataWriteService Writer(string folder)
        => new(new RecoveryCenterService(() => Path.Combine(folder, "recovery")), Backup(folder));

    /// <summary>Copies a file the way the writeback guard does, into the test folder.</summary>
    internal static Func<string, string?> Backup(string folder)
        => path =>
        {
            var copy = Path.Combine(folder, "backups", Guid.NewGuid().ToString("N"), Path.GetFileName(path));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(path, copy);
            return copy;
        };

    /// <summary>The bytes from the start of the picture data to the end of the file.</summary>
    internal static byte[] PictureData(byte[] jpeg)
    {
        var at = 2;
        while (jpeg[at] == 0xFF && jpeg[at + 1] != 0xDA)
            at += 2 + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(at + 2));
        return jpeg[at..];
    }

    /// <summary>A small JPEG with <paramref name="segments"/> behind its JFIF segment.</summary>
    internal static byte[] Jpeg(params (byte Marker, byte[] Payload)[] segments)
    {
        using var image = new MagickImage(MagickColors.SteelBlue, 16, 16);
        var jpeg = image.ToByteArray(MagickFormat.Jpeg);
        return [.. jpeg[..20], .. segments.SelectMany(segment => Segment(segment.Marker, segment.Payload)), .. jpeg[20..]];
    }

    internal static XDocument MainXmp(byte[] jpeg)
    {
        var header = "http://ns.adobe.com/xap/1.0/\0"u8.ToArray();
        var payload = Segments(jpeg).Single(segment => segment.Marker == 0xE1 && segment.Payload.AsSpan().StartsWith(header)).Payload;
        return XDocument.Parse(Encoding.UTF8.GetString(payload[header.Length..]));
    }

    private static List<string> Others(byte[] jpeg)
    {
        var xmp = "http://ns.adobe.com/xap/1.0/\0"u8.ToArray();
        return Segments(jpeg)
            .Where(segment => segment.Marker != 0xED && !(segment.Marker == 0xE1 && segment.Payload.AsSpan().StartsWith(xmp)))
            .Select(segment => $"{segment.Marker:X2} {Convert.ToHexString(segment.Payload)}")
            .ToList();
    }

    private static List<string> Kept(byte[] jpeg)
        => Resources(jpeg).Where(resource => resource.Id != 1028).Select(resource => $"{resource.Id} {Convert.ToHexString(resource.Data)}").ToList();

    private static List<(byte Marker, byte[] Payload)> Segments(byte[] jpeg)
        => SegmentsWithPositions(jpeg).Select(segment => (segment.Marker, jpeg[(segment.At + 4)..(segment.At + 2 + Length(jpeg, segment.At))])).ToList();

    private static List<(byte Marker, int At)> SegmentsWithPositions(byte[] jpeg)
    {
        var segments = new List<(byte, int)>();
        var at = 2;
        while (jpeg[at] == 0xFF && jpeg[at + 1] != 0xDA)
        {
            segments.Add((jpeg[at + 1], at));
            at += 2 + Length(jpeg, at);
        }

        return segments;
    }

    private static int Length(byte[] jpeg, int at) => BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(at + 2));

    private static List<(int Id, byte[] Data)> Resources(byte[] jpeg)
    {
        var header = "Photoshop 3.0\0"u8.ToArray();
        var data = Segments(jpeg).Where(segment => segment.Marker == 0xED).SelectMany(segment => segment.Payload[header.Length..]).ToArray();
        var resources = new List<(int, byte[])>();
        for (var at = 0; at + 12 <= data.Length;)
        {
            var id = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at + 4));
            var nameLength = data[at + 6];
            var sizeAt = at + 6 + ((nameLength + 2) & ~1);
            var size = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(sizeAt));
            resources.Add((id, data[(sizeAt + 4)..(sizeAt + 4 + size)]));
            at = sizeAt + 4 + size + (size & 1);
        }

        return resources;
    }

    /// <summary>The index of a photo with one more picture behind it, as Ultra HDR photos have.</summary>
    internal static byte[] MultiPictureIndex(uint firstSize, uint secondOffset, uint secondSize)
    {
        var index = new List<byte>();
        index.AddRange("MPF\0"u8.ToArray());
        index.AddRange("II*\0"u8.ToArray());
        index.AddRange(Little32(8));
        index.AddRange(Little16(3));
        index.AddRange([.. Little16(0xB000), .. Little16(7), .. Little32(4), .. "0100"u8]);
        index.AddRange([.. Little16(0xB001), .. Little16(4), .. Little32(1), .. Little32(2)]);
        index.AddRange([.. Little16(0xB002), .. Little16(7), .. Little32(32), .. Little32(50)]);
        index.AddRange(Little32(0));
        index.AddRange([.. Little32(0x030000), .. Little32(firstSize), .. Little32(0), .. Little16(0), .. Little16(0)]);
        index.AddRange([.. Little32(0), .. Little32(secondSize), .. Little32(secondOffset), .. Little16(0), .. Little16(0)]);
        return [.. index];
    }

    private static byte[] Little16(ushort value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
        return bytes;
    }

    private static byte[] Little32(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        return bytes;
    }

    private static byte[] Segment(byte marker, byte[] payload)
        => [0xFF, marker, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2), .. payload];

    private static byte[] Resource(ushort id, byte[] data)
    {
        var numbers = new byte[8];
        BinaryPrimitives.WriteUInt16BigEndian(numbers, id);
        BinaryPrimitives.WriteInt32BigEndian(numbers.AsSpan(4), data.Length);
        return [.. "8BIM"u8, .. numbers, .. data, .. new byte[data.Length & 1]];
    }
}
