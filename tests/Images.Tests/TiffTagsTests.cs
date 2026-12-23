using System.Buffers.Binary;
using System.IO;
using System.Text;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class TiffTagsTests
{
    private static readonly byte[] ModelPosition = [.. new byte[48]];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EditedTiff_KeepsItsCameraDateAndLocation(bool littleEndian)
    {
        using var temp = TestDirectory.Create();
        var path = WriteTiff(temp.Path, "scan.tif", littleEndian);
        var before = Describe(path);
        Assert.Contains("Artist=First page", before, StringComparison.Ordinal);
        Assert.Contains("DateTimeOriginal=2026:07:04 09:30:00", before, StringComparison.Ordinal);
        Assert.Contains("GPSLatitude=", before, StringComparison.Ordinal);

        ImageExportService.Overwrite(path, [Operation("flip-horizontal")]);

        Assert.Equal(before, Describe(path));
        using var pages = MagickSafeReader.ReadCollection(path);
        Assert.Equal(2, pages.Count);
        Assert.Contains("Second page", Encoding.ASCII.GetString(ReadBlocks(path)[1]), StringComparison.Ordinal);
        Assert.DoesNotContain("Second page", Encoding.ASCII.GetString(ReadBlocks(path)[0]), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TiffLocation_IsFoundAndRemovedFromEveryPage(bool littleEndian)
    {
        using var temp = TestDirectory.Create();
        var path = WriteTiff(temp.Path, "scan.tif", littleEndian);

        // Both pages have the same two tags, which count once.
        Assert.Equal(2, MetadataEditService.PreviewStrip(path, MetadataStripCategory.Gps).RemovedCount);
        Assert.Equal(2, MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps).RemovedCount);

        var tags = Describe(path);
        Assert.DoesNotContain("GPS", tags, StringComparison.Ordinal);
        Assert.Contains("Make=A scanner", tags, StringComparison.Ordinal);
        Assert.Equal(2, ReadBlocks(path).Count(block => block.AsSpan().IndexOf("A scanner"u8) > 0));
        Assert.Equal(0, MetadataEditService.PreviewStrip(path, MetadataStripCategory.Gps).RemovedCount);
    }

    [Theory]
    [InlineData(".jpg")]
    [InlineData(".png")]
    [InlineData(".webp")]
    [InlineData(".tif")]
    public void ExportedPage_HasTheTagsOfThatPage(string extension)
    {
        using var temp = TestDirectory.Create();
        var path = WriteTiff(temp.Path, "scan.tif", littleEndian: true);

        var copy = ImageExportService.Save(path, Path.Combine(temp.Path, "copy" + extension), [], pageIndex: 1);

        var artist = extension == ".tif"
            ? ReadTiffTags(copy).GetValue(ExifTag.Artist)?.Value
            : ReadExif(copy)?.GetValue(ExifTag.Artist)?.Value;
        Assert.Equal("Second page", artist);
    }

    [Theory]
    [InlineData("plain", false)]
    [InlineData("map", true)]
    [InlineData("half float", true)]
    [InlineData("float", false)]
    [InlineData("32-bit numbers", true)]
    [InlineData("signed", true)]
    [InlineData("second picture", true)]
    [InlineData("smaller copy", false)]
    public void HoldsMoreThanPages_FindsWhatARewriteWouldLose(string kind, bool expected)
    {
        using var stream = new MemoryStream(BuildTiff(littleEndian: true, tiff => kind switch
        {
            "map" => [(33922, 7, ModelPosition)],
            "half float" => [(339, 3, tiff.Short(3))],
            "float" => [(258, 3, tiff.Short(32)), (339, 3, tiff.Short(3))],
            "32-bit numbers" => [(258, 3, tiff.Short(32))],
            "signed" => [(339, 3, tiff.Short(2))],
            "second picture" => [(330, 4, tiff.Long(tiff.AddDirectory(0, (256, 3, tiff.Short(2)), (257, 3, tiff.Short(2)))))],
            "smaller copy" => [(330, 4, tiff.Long(tiff.AddDirectory(0, (254, 4, tiff.Long(1)), (256, 3, tiff.Short(2)))))],
            _ => []
        }));

        Assert.Equal(expected, TiffTags.HoldsMoreThanPages(stream));
        Assert.Equal(kind == "map", TiffTags.HasMapPosition(stream));
    }

    [Fact]
    public void MapPosition_CountsAsALocationThatAnEditCannotKeep()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "map.tif");
        File.WriteAllBytes(path, BuildTiff(littleEndian: true, _ => [(33922, 7, ModelPosition)]));

        Assert.Contains("Tiff:MapPosition", MetadataEditService.PreviewStrip(path, MetadataStripCategory.Gps).RemovedTagNames);
        Assert.DoesNotContain("Tiff:MapPosition", MetadataEditService.PreviewStrip(path, MetadataStripCategory.All & ~MetadataStripCategory.Gps).RemovedTagNames);
        Assert.Throws<InPlaceEditRefusedException>(() => ImageExportService.Overwrite(path, [Operation("flip-horizontal")]));
    }

    [Theory]
    [InlineData("photo.dng")]
    [InlineData("photo.nef")]
    [InlineData("photo.orf")]
    [InlineData("photo.raf")]
    [InlineData("photo.cr3")]
    public void RawPhoto_BringsItsTagsWithoutTheMakerNote(string name)
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, name);
        File.WriteAllBytes(path, WriteRaw(name));
        using var image = new MagickImage(MagickColors.Gray, 4, 4);

        CodecMetadata.Restore(path, [image]);

        var exif = image.GetExifProfile();
        Assert.Equal("A camera", exif?.GetValue(ExifTag.Make)?.Value);
        Assert.Equal("2026:07:04 09:30:00", exif?.GetValue(ExifTag.DateTimeOriginal)?.Value);
        Assert.NotNull(exif?.GetValue(ExifTag.GPSLatitude));
        if (!name.EndsWith(".raf", StringComparison.Ordinal))
            Assert.Null(exif?.GetValue(ExifTag.MakerNote));
    }

    [Fact]
    public void RawPhotoOfAnUnknownKind_IsNeverCalledClean()
    {
        using var temp = TestDirectory.Create();
        // The oldest Canon format: it starts like a TIFF, but holds no directory.
        var path = Path.Combine(temp.Path, "photo.crw");
        File.WriteAllBytes(path, [.. "II"u8, 0x1A, 0, 0, 0, .. "HEAPCCDR"u8, .. new byte[200]]);

        Assert.Null(CodecMetadata.ReadRawExif(path));
        Assert.True(MetadataEditService.PreviewStrip(path, MetadataStripCategory.Gps).ReadFailed);
    }

    [Fact]
    public void Shrink_DropsTheLongestValuesFirst()
    {
        var block = BuildExif(littleEndian: false, new byte[90_000]);

        var shorter = TiffTags.Shrink(block, 65_533);

        Assert.InRange(shorter.Length, 1, 65_533);
        var exif = new ExifProfile(shorter);
        Assert.Equal("A camera", exif.GetValue(ExifTag.Make)?.Value);
        Assert.NotNull(exif.GetValue(ExifTag.GPSLatitude));
        Assert.Null(exif.GetValue(ExifTag.MakerNote));
    }

    [Fact]
    public void DamagedFiles_NeverHangOrReadOutsideTheFile()
    {
        var random = new Random(140_07);
        var tiff = BuildTiff(littleEndian: true, _ => [(33922, 7, ModelPosition)]);
        for (var i = 0; i < 3000; i++)
        {
            var damaged = tiff[..random.Next(8, tiff.Length + 1)];
            for (var change = random.Next(1, 6); change > 0; change--)
                damaged[random.Next(4, damaged.Length)] = (byte)(random.Next(3) == 0 ? 0xFF : random.Next(256));

            using var stream = new MemoryStream(damaged);
            Assert.All(TiffTags.Read(stream), block => Assert.InRange(block.Length, 0, 100_000));
            TiffTags.HoldsMoreThanPages(stream);
            TiffTags.ReadRaw(stream);
        }
    }

    // Two pages with a camera, a date, a location and an artist each, straight from the TIFF layout.
    private static string WriteTiff(string folder, string name, bool littleEndian)
    {
        var tiff = new JpegMetadataSamples.ExifBuilder(littleEndian);
        var second = AddPage(tiff, next: 0, "Second page\0");
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, tiff.Build(AddPage(tiff, second, "First page\0"))[6..]);
        return path;
    }

    private static byte[] BuildTiff(
        bool littleEndian,
        Func<JpegMetadataSamples.ExifBuilder, (ushort Tag, ushort Type, byte[] Value)[]> createExtra)
    {
        var tiff = new JpegMetadataSamples.ExifBuilder(littleEndian);
        return tiff.Build(AddPage(tiff, next: 0, "Someone\0", createExtra(tiff)))[6..];
    }

    private static uint AddPage(
        JpegMetadataSamples.ExifBuilder tiff,
        uint next,
        string artist,
        params (ushort Tag, ushort Type, byte[] Value)[] extra)
    {
        var bits = extra.FirstOrDefault(entry => entry.Tag == 258).Value ?? tiff.Short(8);
        var pixels = Enumerable.Repeat((byte)0x40, 16 * 4).ToArray();
        (ushort Tag, ushort Type, byte[] Value)[] entries =
        [
            (256, 3, tiff.Short(4)), (257, 3, tiff.Short(4)), (258, 3, bits), (259, 3, tiff.Short(1)), (262, 3, tiff.Short(1)),
            (271, 2, "A scanner\0"u8.ToArray()), (273, 4, tiff.Long(tiff.Add(pixels))), (277, 3, tiff.Short(1)),
            (278, 3, tiff.Short(4)), (279, 4, tiff.Long(16)), (315, 2, Encoding.ASCII.GetBytes(artist)),
            .. extra.Where(entry => entry.Tag != 258),
            (34665, 4, tiff.Long(AddDetails(tiff, []))), (34853, 4, tiff.Long(AddLocation(tiff)))
        ];
        return tiff.AddDirectory(next, [.. entries.OrderBy(entry => entry.Tag)]);
    }

    private static uint AddDetails(JpegMetadataSamples.ExifBuilder tiff, byte[] makerNote)
        => tiff.AddDirectory(0,
        [
            (0x9003, 2, "2026:07:04 09:30:00\0"u8.ToArray()),
            .. makerNote.Length == 0 ? Array.Empty<(ushort, ushort, byte[])>() : [(0x927C, 7, makerNote)]
        ]);

    private static uint AddLocation(JpegMetadataSamples.ExifBuilder tiff)
        => tiff.AddDirectory(0,
            (1, 2, "N\0"u8.ToArray()),
            (2, 5, [.. tiff.Long(27), .. tiff.Long(1), .. tiff.Long(20), .. tiff.Long(1), .. tiff.Long(30), .. tiff.Long(1)]));

    private static byte[] BuildExif(bool littleEndian, byte[] makerNote)
    {
        var exif = new JpegMetadataSamples.ExifBuilder(littleEndian);
        return exif.Build(exif.AddDirectory(0,
            (256, 4, exif.Long(9000)), // the size of the sensor data
            (271, 2, "A camera\0"u8.ToArray()),
            (34665, 4, exif.Long(AddDetails(exif, makerNote))),
            (34853, 4, exif.Long(AddLocation(exif)))));
    }

    private static byte[] WriteRaw(string name)
    {
        var exif = BuildExif(littleEndian: true, new byte[300]);
        var tiff = exif[6..];
        switch (Path.GetExtension(name))
        {
            case ".orf":
                tiff[2] = (byte)'R';
                tiff[3] = (byte)'O';
                return tiff;

            case ".raf":
                var header = new byte[100];
                "FUJIFILMCCD-RAW "u8.CopyTo(header);
                BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(84), header.Length);
                return
                [
                    .. header, 0xFF, 0xD8, 0xFF, 0xE1, (byte)((exif.Length + 2) >> 8), (byte)(exif.Length + 2), .. exif,
                    0xFF, 0xDA, 0, 2, 0xFF, 0xD9
                ];

            case ".cr3":
                var main = new JpegMetadataSamples.ExifBuilder(littleEndian: true);
                var details = new JpegMetadataSamples.ExifBuilder(littleEndian: true);
                var location = new JpegMetadataSamples.ExifBuilder(littleEndian: true);
                byte[] tags =
                [
                    .. Box("CMT1", main.Build(main.AddDirectory(0, (271, 2, "A camera\0"u8.ToArray())))[6..]),
                    .. Box("CMT2", details.Build(AddDetails(details, new byte[300]))[6..]),
                    .. Box("CMT3", new byte[40]),
                    .. Box("CMT4", location.Build(AddLocation(location))[6..])
                ];
                return
                [
                    .. Box("ftyp", [.. "crx \0\0\0\u0001crx isom"u8]),
                    .. Box("moov", [.. Box("uuid", [.. new byte[16], .. tags]), .. Box("trak", new byte[8])]),
                    .. Box("mdat", new byte[64])
                ];

            default:
                return tiff;
        }
    }

    private static byte[] Box(string type, byte[] content)
    {
        var header = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(header, content.Length + 8);
        Encoding.ASCII.GetBytes(type).CopyTo(header, 4);
        return [.. header, .. content];
    }

    private static List<byte[]> ReadBlocks(string path)
    {
        using var stream = File.OpenRead(path);
        return TiffTags.Read(stream);
    }

    // EXIF data is a small TIFF file, so the library's own parser reads the tags of a whole one.
    private static ExifProfile ReadTiffTags(string path)
        => new([.. "Exif\0\0"u8, .. File.ReadAllBytes(path)]);

    private static IExifProfile? ReadExif(string path)
    {
        using var image = MagickSafeReader.Read(path);
        CodecMetadata.Restore(path, [image]);
        return image.GetExifProfile();
    }

    private static string Describe(string path)
    {
        ushort[] owned = [271, 315, 0x9003, 1, 2];
        return string.Join('\n', ReadTiffTags(path).Values
            .Where(value => owned.Contains((ushort)value.Tag))
            .Select(value => $"{value.Tag}={(value.GetValue() is Array many ? string.Join(' ', many.Cast<object>()) : value.GetValue())}")
            .Order(StringComparer.Ordinal));
    }

    private static EditOperation Operation(string kind)
        => new(kind, kind, DateTimeOffset.UtcNow, true, new Dictionary<string, string>());
}
