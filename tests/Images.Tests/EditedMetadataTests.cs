using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class EditedMetadataTests
{
    private const string PhotoshopHeader = "Photoshop 3.0\0";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LosslessRotate_KeepsEveryTagAndNoOldPicture(bool littleEndian)
    {
        using var temp = TestDirectory.Create();
        var path = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 64, 48, littleEndian);
        var before = Tags.Read(path);
        Assert.True(JpegMetadataSamples.HoldsOldPicture(File.ReadAllBytes(path)));

        var result = JpegTranTransformService.TryApplyExactRotation(path, LosslessJpegRotation.Rotate90, 64, 48, RealJpegTran());

        Assert.True(result.Applied, result.Message);
        // The pixels are upright now, so the tag that says "turn me" has to agree.
        AssertKept(before with { Orientation = 1 }, path, 48, 64);
        AssertExtendedPacket(path);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LosslessCrop_KeepsEveryTagAndNoOldPicture(bool littleEndian)
    {
        using var temp = TestDirectory.Create();
        var path = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 64, 48, littleEndian);
        var before = Tags.Read(path);

        var result = JpegTranTransformService.TryApplyExactCrop(path, new PixelSelection(16, 16, 32, 16), 64, 48, RealJpegTran());

        Assert.True(result.Applied, result.Message);
        AssertKept(before, path, 32, 16);
        AssertExtendedPacket(path);
    }

    [Theory]
    [InlineData(".jpg")]
    [InlineData(".png")]
    [InlineData(".tif")]
    [InlineData(".webp")]
    public void ReencodedCrop_KeepsTagsAndNoOldPicture(string extension)
    {
        using var temp = TestDirectory.Create();
        var photo = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 64, 48);
        var path = photo;
        if (extension != ".jpg")
        {
            path = Path.Combine(temp.Path, "photo" + extension);
            using var image = new MagickImage(photo) { Format = Enum.Parse<MagickFormat>(extension[1..], ignoreCase: true) };
            using var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
            CodecMetadata.Write([image], stream, image.Write);
        }

        ImageExportService.Overwrite(path, [Crop(3, 5, 31, 17)], JpegTranRuntimeStatus.Missing("not here"), null);

        using var edited = new MagickImage(path);
        CodecMetadata.Restore(path, [edited]);
        Assert.Equal((31u, 17u), (edited.Width, edited.Height));
        Assert.False(JpegMetadataSamples.HoldsOldPicture(File.ReadAllBytes(path)));
        Assert.Equal("4", XmpValue(edited, "Rating"));
        Assert.Equal("31", XmpValue(edited, "PixelXDimension"));
        Assert.Equal("A camera maker", edited.GetExifProfile()?.GetValue(ExifTag.Make)?.Value);
        Assert.Equal((Number)17u, edited.GetExifProfile()?.GetValue(ExifTag.PixelYDimension)?.Value);
        if (extension == ".jpg")
            AssertExtendedPacket(path);
    }

    [Fact]
    public void LongPacketOfSeveralSegments_SurvivesAReencode()
    {
        using var temp = TestDirectory.Create();
        var path = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 64, 48);
        var packet = JpegMetadataSamples.Xmp("", $"<dc:source xmlns:dc=\"http://purl.org/dc/elements/1.1/\">{new string('y', 150_000)}</dc:source>");
        using (var image = new MagickImage(path))
        {
            CodecMetadata.Restore(path, [image]);
            JpegMetadataSegments.SetExtendedXmp(image, packet);
            using var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
            CodecMetadata.Write([image], stream, image.Write);
        }

        ImageExportService.Overwrite(path, [Crop(3, 5, 31, 17)], JpegTranRuntimeStatus.Missing("not here"), null);

        using var edited = new MagickImage(path);
        CodecMetadata.Restore(path, [edited]);
        Assert.Equal(packet, JpegMetadataSegments.GetExtendedXmp(edited));
        Assert.Equal(Convert.ToHexString(MD5.HashData(packet)), XmpValue(edited, "HasExtendedXMP"));
        Assert.Equal(3, File.ReadAllBytes(path).AsSpan().Count("http://ns.adobe.com/xmp/extension/"u8));
    }

    [Fact]
    public void HiddenLocations_AreRemovedFromAPhoto()
    {
        using var temp = TestDirectory.Create();
        var path = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 64, 48, hiddenLocation: true);

        var removed = MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps).RemovedTagNames;

        Assert.Equal(["GPSLatitude", "GPSLatitudeRef", "Xmp:GPSLatitude"], removed.Order(StringComparer.Ordinal));
        AssertExtendedPacket(path);
        using var cleaned = new MagickImage(path);
        CodecMetadata.Restore(path, [cleaned]);
        Assert.DoesNotContain("GPSLatitude", Encoding.UTF8.GetString(JpegMetadataSegments.GetExtendedXmp(cleaned)!), StringComparison.Ordinal);
        Assert.Equal(-1, File.ReadAllBytes(path).AsSpan().IndexOf(new byte[] { (byte)'8', (byte)'B', (byte)'I', (byte)'M', 0x04, 0x22 }));
        Assert.Equal("A caption", cleaned.GetIptcProfile()?.GetValue(IptcTag.Caption)?.Value);
        Assert.Equal(0, MetadataEditService.PreviewStrip(path, MetadataStripCategory.Gps).RemovedCount);

        MetadataEditService.StripMetadata(path, MetadataStripCategory.All);
        Assert.Equal(-1, File.ReadAllBytes(path).AsSpan().IndexOf("http://ns.adobe.com/xmp/extension/"u8));
    }

    [Fact]
    public void ExportedCopy_HoldsNoOldPicture()
    {
        using var temp = TestDirectory.Create();
        var path = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 64, 48);
        var target = Path.Combine(temp.Path, "copy.jpg");

        ImageExportService.Save(path, target, [Crop(0, 0, 20, 20)]);

        Assert.False(JpegMetadataSamples.HoldsOldPicture(File.ReadAllBytes(target)));
    }

    [Fact]
    public void RefreshExif_NeverMovesAnything()
    {
        var before = JpegMetadataSamples.Exif(littleEndian: false, 64, 48);
        var after = before.ToArray();

        EditedMetadata.RefreshExif(after, 80, 70_000, turnedUpright: false);

        var exif = new ExifProfile(after);
        Assert.Equal((Number)80u, exif.GetValue(ExifTag.PixelXDimension)?.Value);
        // Too big for the short number the camera used, so the entry became a long one.
        Assert.Equal((Number)70_000u, exif.GetValue(ExifTag.PixelYDimension)?.Value);
        var makerNote = exif.GetValue(ExifTag.MakerNote)?.Value;
        Assert.NotNull(makerNote);
        Assert.Equal("MAKER\0serial 123456", Encoding.ASCII.GetString(makerNote, 0, 19));
        Assert.All(makerNote.Skip(19), value => Assert.Equal(0, value));
    }

    [Fact]
    public void RefreshExif_BlanksThumbnailsStoredAsPlainPixels()
    {
        // A directory with an orientation, then one with two strips of raw pixels.
        byte[] exif =
        [
            .. "MM\0*"u8, 0, 0, 0, 8,
            0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, 6, 0, 0, 0, 0, 0, 26,
            0, 2, 0x01, 0x11, 0, 3, 0, 0, 0, 2, 0, 56, 0, 60, 0x01, 0x17, 0, 3, 0, 0, 0, 2, 0, 4, 0, 4, 0, 0, 0, 0,
            1, 2, 3, 4, 5, 6, 7, 8, 9
        ];

        EditedMetadata.RefreshExif(exif, 10, 10, turnedUpright: false);

        Assert.Equal([0, 0, 0, 0, 0, 0, 0, 0, 9], exif[56..]);
        Assert.Equal([0, 0, 0, 0], exif[22..26]);
        Assert.Equal(6, exif[19]);
    }

    [Fact]
    public void RefreshExif_IgnoresAThumbnailThatPointsAtTheTags()
    {
        byte[] exif =
        [
            .. "MM\0*"u8, 0, 0, 0, 8,
            0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, 6, 0, 0, 0, 0, 0, 26,
            0, 2, 0x02, 0x01, 0, 4, 0, 0, 0, 1, 0, 0, 0, 9, 0x02, 0x02, 0, 4, 0, 0, 0, 1, 0, 0, 0, 14, 0, 0, 0, 0
        ];

        EditedMetadata.RefreshExif(exif, 10, 10, turnedUpright: false);

        Assert.Equal([0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, 6, 0, 0, 0, 0, 0, 0], exif[8..26]);
    }

    [Fact]
    public void RemovePhotoshopThumbnails_LeavesOtherDataAsItWas()
    {
        var resources = JpegMetadataSamples.Photoshop();

        var kept = EditedMetadata.RemovePhotoshopThumbnails(resources);

        Assert.False(JpegMetadataSamples.HoldsOldPicture(kept));
        Assert.Equal([.. resources[..26], .. resources[^16..]], kept);
        Assert.Same(kept, EditedMetadata.RemovePhotoshopThumbnails(kept));
    }

    [Fact]
    public void RefreshXmp_ReturnsTheSamePacketWhenNothingIsStale()
    {
        var packet = JpegMetadataSamples.Xmp("xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmp:Rating=\"5\"");

        Assert.Same(packet, EditedMetadata.RefreshXmp(packet, 10, 20, turnedUpright: true));
    }

    [Fact]
    public void RefreshXmp_LeavesTheSizeOfSourceFilesAlone()
    {
        var packet = JpegMetadataSamples.Xmp(
            "xmlns:exif=\"http://ns.adobe.com/exif/1.0/\" xmlns:xmpMM=\"http://ns.adobe.com/xap/1.0/mm/\" exif:PixelXDimension=\"900\"",
            "<xmpMM:Pantry><rdf:Bag><rdf:li><rdf:Description exif:PixelXDimension=\"4000\"/></rdf:li></rdf:Bag></xmpMM:Pantry>");

        var refreshed = Encoding.UTF8.GetString(EditedMetadata.RefreshXmp(packet, 10, 20, turnedUpright: false)!);

        Assert.Contains("PixelXDimension=\"10\"", refreshed, StringComparison.Ordinal);
        Assert.Contains("PixelXDimension=\"4000\"", refreshed, StringComparison.Ordinal);
        Assert.DoesNotContain("PixelXDimension=\"900\"", refreshed, StringComparison.Ordinal);
    }

    [Fact]
    public void RefreshXmp_KeepsLineBreaksInCaptions()
    {
        var packet = JpegMetadataSamples.Xmp(
            "xmlns:exif=\"http://ns.adobe.com/exif/1.0/\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" exif:PixelXDimension=\"900\"",
            "<dc:source>first\nsecond</dc:source>");

        var refreshed = Encoding.UTF8.GetString(EditedMetadata.RefreshXmp(packet, 10, 20, turnedUpright: false)!);

        Assert.Contains("first\nsecond", refreshed, StringComparison.Ordinal);
    }

    [Fact]
    public void RefreshXmp_DropsAnUnreadablePacketOnlyWhenItHoldsAPicture()
    {
        var harmless = "<x:xmpmeta broken"u8.ToArray();
        var withPicture = Encoding.ASCII.GetBytes("<x:xmpmeta broken " + Convert.ToBase64String(JpegMetadataSamples.OldPicture));

        Assert.Same(harmless, EditedMetadata.RefreshXmp(harmless, 10, 20, turnedUpright: false));
        Assert.Null(EditedMetadata.RefreshXmp(withPicture, 10, 20, turnedUpright: false));
    }

    [Fact]
    public void DamagedMetadata_NeverFailsTheEdit()
    {
        var random = new Random(140_06);
        var exif = JpegMetadataSamples.Exif(littleEndian: true, 64, 48);
        var resources = JpegMetadataSamples.Photoshop();
        for (var i = 0; i < 4000; i++)
        {
            foreach (var original in new[] { exif, resources })
            {
                var damaged = original[..random.Next(original.Length + 1)];
                for (var change = random.Next(6); change > 0 && damaged.Length > 0; change--)
                    damaged[random.Next(damaged.Length)] = (byte)(random.Next(3) == 0 ? 0xFF : random.Next(256));

                EditedMetadata.RefreshExif(damaged, 10, 10, turnedUpright: true);
                EditedMetadata.RemovePhotoshopThumbnails(damaged);
            }
        }
    }

    // V140-357: a PNG preview inside kept metadata, such as a C2PA thumbnail, is blanked too, and
    // the bytes around it stay.
    [Fact]
    public void ErasePictures_BlanksAPngPreview_AndLeavesTheRest()
    {
        using var preview = new MagickImage(MagickColors.OrangeRed, 8, 8);
        var png = preview.ToByteArray(MagickFormat.Png);
        byte[] data = [.. "jumb c2pa.thumbnail.claim.png "u8, .. png, .. " after"u8];

        Assert.True(EditedMetadata.ErasePictures(data));

        Assert.True(data.AsSpan().IndexOf("PNG\r\n"u8) < 0 && data.AsSpan().IndexOf("IDAT"u8) < 0);
        Assert.True(data.AsSpan().StartsWith("jumb c2pa.thumbnail.claim.png "u8));
        Assert.True(data.AsSpan().EndsWith(" after"u8));
    }

    [Fact]
    public async Task CraftedMetadata_IsReadOnlyOnce()
    {
        // Every sixth byte looks like the start of a picture whose segments run to the end.
        byte[] piece = [0xFF, 0xE0, 0x00, 0x04, 0x00, 0xD8];
        var crafted = Enumerable.Repeat(piece, 700_000).SelectMany(bytes => bytes).ToArray();

        var work = Task.Run(() => EditedMetadata.ErasePictures(crafted), TestContext.Current.CancellationToken);

        Assert.False(await work.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Refresh_DropsALongPacketWithMissingPieces()
    {
        using var temp = TestDirectory.Create();
        var path = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 64, 48);
        var bytes = File.ReadAllBytes(path);
        var firstPiece = bytes.AsSpan().IndexOf("http://ns.adobe.com/xmp/extension/"u8);
        // Rename the first piece, so the second one is left without a beginning.
        bytes[firstPiece + 35] ^= 1;

        using var refreshed = new MemoryStream();
        JpegMetadataSegments.Refresh(new MemoryStream(bytes), refreshed, 64, 48, turnedUpright: false);

        Assert.False(JpegMetadataSamples.HoldsOldPicture(refreshed.ToArray()));
        Assert.True(refreshed.ToArray().AsSpan().IndexOf("http://ns.adobe.com/xmp/extension/"u8) < 0);
    }

    [Fact]
    public void Refresh_KeepsTheTagsOfOlderCameras()
    {
        // Kodak and early Canon models used segments of their own, with a preview among the tags.
        byte[] jpeg =
        [
            0xFF, 0xD8,
            .. Segment(0xE0, [.. "II"u8, 0x1A, 0, 0, 0, .. "HEAPJPGM owner name"u8, .. JpegMetadataSamples.OldPicture]),
            .. Segment(0xE3, [.. "Meta\0\0II*\0 border name"u8, .. JpegMetadataSamples.OldPicture]),
            .. Segment(0xE3, [.. "thermal pixels"u8]),
            0xFF, 0xDA, 1, 2, 3, 0xFF, 0xD9
        ];

        using var refreshed = new MemoryStream();
        JpegMetadataSegments.Refresh(new MemoryStream(jpeg), refreshed, 16, 8, turnedUpright: false);

        var result = refreshed.ToArray();
        Assert.False(JpegMetadataSamples.HoldsOldPicture(result));
        Assert.True(result.AsSpan().IndexOf("owner name"u8) > 0);
        Assert.True(result.AsSpan().IndexOf("border name"u8) > 0);
        Assert.True(result.AsSpan().IndexOf("thermal pixels"u8) < 0);
    }

    [Fact]
    public void Refresh_ReadsExifAndPhotoshopDataAcrossSegments()
    {
        // One preview cut in two by the segment border, in both kinds of data.
        var exif = JpegMetadataSamples.Exif(littleEndian: true, 64, 48);
        var resources = JpegMetadataSamples.Photoshop();
        byte[] jpeg =
        [
            0xFF, 0xD8,
            .. Segment(0xE1, exif[..200]),
            .. Segment(0xE1, [.. "Exif\0\0"u8, .. exif[200..]]),
            .. Segment(0xED, [.. Encoding.ASCII.GetBytes(PhotoshopHeader), .. resources[..200]]),
            .. Segment(0xED, [.. Encoding.ASCII.GetBytes(PhotoshopHeader), .. resources[200..]]),
            0xFF, 0xDA, 1, 2, 3, 0xFF, 0xD9
        ];

        using var refreshed = new MemoryStream();
        JpegMetadataSegments.Refresh(new MemoryStream(jpeg), refreshed, 16, 8, turnedUpright: false);

        var result = refreshed.ToArray();
        Assert.False(JpegMetadataSamples.HoldsOldPicture(result));
        Assert.Equal(new byte[] { 0xFF, 0xDA, 1, 2, 3, 0xFF, 0xD9 }, result[^7..]);
        Assert.True(result.AsSpan().IndexOf("A caption"u8) > 0);
        Assert.True(result.AsSpan().IndexOf("A camera maker"u8) > 0);
    }

    private static byte[] Segment(byte marker, byte[] payload)
        => [0xFF, marker, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2), .. payload];

    private static void AssertKept(Tags before, string path, uint width, uint height)
    {
        var after = Tags.Read(path);
        Assert.Equal((width, height), (after.Width, after.Height));
        Assert.Equal(before.ExifTags, after.ExifTags);
        Assert.Equal(before.Taken, after.Taken);
        Assert.Equal(before.Latitude, after.Latitude);
        Assert.Equal(before.Orientation, after.Orientation);
        Assert.Equal(before.Orientation.ToString(), after.XmpOrientation);
        Assert.Equal(before.Rating, after.Rating);
        Assert.Equal(before.Caption, after.Caption);
        Assert.Equal(before.Comment, after.Comment);
        Assert.Equal(before.ColorProfile, after.ColorProfile);

        // Every place the size is written down: EXIF, its two copies there, and XMP.
        Assert.Equal([width, height], after.ExifSizes);
        Assert.Equal([$"{width}", $"{height}", $"{width}", $"{height}"], after.XmpSizes);

        var bytes = File.ReadAllBytes(path);
        Assert.False(JpegMetadataSamples.HoldsOldPicture(bytes));
        Assert.True(bytes.AsSpan(2).IndexOf(new byte[] { 0xFF, 0xD8, 0xFF }) < 0);
    }

    private static void AssertExtendedPacket(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var header = "http://ns.adobe.com/xmp/extension/\0"u8;
        var at = bytes.AsSpan().IndexOf(header) + header.Length;
        Assert.True(at > header.Length);
        var name = Encoding.ASCII.GetString(bytes, at, 32);
        var length = (bytes[at + 34] << 8) + bytes[at + 35];
        var packet = bytes[(at + 40)..(at + 40 + length)];

        Assert.Contains(JpegMetadataSamples.ExtendedNote, Encoding.UTF8.GetString(packet), StringComparison.Ordinal);
        Assert.Equal(name, Convert.ToHexString(MD5.HashData(packet)));
        using var image = new MagickImage(path);
        Assert.Equal(name, XmpValue(image, "HasExtendedXMP"));
    }

    private static JpegTranRuntimeStatus RealJpegTran()
    {
        var runtime = JpegTranRuntime.Inspect();
        Assert.SkipUnless(runtime.Available, "jpegtran isn't staged in this checkout; run scripts\\Prepare-JpegTranBundle.ps1.");
        return runtime;
    }

    private static EditOperation Crop(int x, int y, int width, int height)
        => new("crop", "crop", DateTimeOffset.UtcNow, true, new Dictionary<string, string>
        {
            ["x"] = $"{x}", ["y"] = $"{y}", ["width"] = $"{width}", ["height"] = $"{height}"
        });

    private static string? XmpValue(MagickImage image, string name)
    {
        var document = image.GetXmpProfile()?.ToXDocument();
        return document?.Descendants().Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == name)?.Value ??
               document?.Descendants().FirstOrDefault(element => element.Name.LocalName == name)?.Value;
    }

    private sealed record Tags(
        uint Width,
        uint Height,
        string ExifTags,
        string? Taken,
        string Latitude,
        int Orientation,
        string? XmpOrientation,
        string? Rating,
        string? Caption,
        string? Comment,
        string ColorProfile,
        uint[] ExifSizes,
        string?[] XmpSizes)
    {
        public static Tags Read(string path)
        {
            using var image = new MagickImage(path);
            var exif = image.GetExifProfile()!;
            return new Tags(
                image.Width,
                image.Height,
                string.Join(' ', exif.Values.Select(value => value.Tag.ToString()).Order(StringComparer.Ordinal)),
                exif.GetValue(ExifTag.DateTimeOriginal)?.Value,
                string.Join(' ', exif.GetValue(ExifTag.GPSLatitude)!.Value),
                exif.GetValue(ExifTag.Orientation)!.Value,
                XmpValue(image, "Orientation"),
                XmpValue(image, "Rating"),
                image.GetIptcProfile()?.GetValue(IptcTag.Caption)?.Value,
                image.Comment,
                Convert.ToHexString(SHA256.HashData(image.GetColorProfile()!.ToByteArray())),
                [(uint)exif.GetValue(ExifTag.PixelXDimension)!.Value, (uint)exif.GetValue(ExifTag.PixelYDimension)!.Value],
                [XmpValue(image, "PixelXDimension"), XmpValue(image, "PixelYDimension"), XmpValue(image, "ImageWidth"), XmpValue(image, "ImageLength")]);
        }
    }
}
