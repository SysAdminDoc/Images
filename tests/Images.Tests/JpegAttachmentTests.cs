using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Xml.Linq;
using ImageMagick;
using Images.Localization;
using Images.Services;

namespace Images.Tests;

public sealed class JpegAttachmentTests
{
    private static readonly XNamespace Camera = "http://ns.google.com/photos/1.0/camera/";
    private static readonly XNamespace Container = "http://ns.google.com/photos/1.0/container/";
    private static readonly XNamespace Item = "http://ns.google.com/photos/1.0/container/item/";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StripLocation_CleansVideoAndFixesChunkOffsetsAndDirectory(bool hdr)
    {
        using var temp = TestDirectory.Create();
        var path = Photo(temp, Video(location: true, wide: hdr), hdr);

        var result = MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps);

        Assert.False(result.MotionVideoRemoved);
        Assert.Contains("Video:Location", result.RemovedTagNames);
        var bytes = File.ReadAllBytes(path);
        AssertVideo(bytes, Video(location: false, wide: hdr), hdr);
        if (hdr)
        {
            Assert.True(GainMapInspectionService.Inspect(path).Present);
            Assert.NotNull(GainMapInspectionService.ExtractGainMap(path));
            Assert.DoesNotContain("GPSLatitude", Encoding.Latin1.GetString(bytes));
        }
        Assert.Equal(0, MetadataEditService.PreviewStrip(path, MetadataStripCategory.Gps).RemovedCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StripLocation_ExplainsOnlyAnActualVideoLoss(bool truncated)
    {
        using var temp = TestDirectory.Create();
        var path = Photo(temp, truncated ? Video(location: true)[..^1] : [], hdr: true);
        var writer = JpegMetadataRewriteTests.Writer(temp.Path);

        var result = writer.StripLocation(path, "Remove location", "batch");

        Assert.Equal(truncated, result.MotionVideoRemoved);
        var status = result.Describe("Done");
        if (truncated)
        {
            Assert.Contains(Strings.MainMotionVideoRemoved, status, StringComparison.Ordinal);
        }
        else
            Assert.Equal("Done", status);
        Assert.Null(MotionPhotoService.Detect(path));
        var bytes = File.ReadAllBytes(path);
        AssertStill(bytes);
        var (start, length) = Assert.NotNull(GainMapInspectionService.FindSecondaryJpeg(bytes));
        Assert.Equal(bytes.Length, start + length);
        Assert.Equal(length, (int?)Items(bytes).Last().Attribute(Item + "Length"));
        Assert.True(GainMapInspectionService.Inspect(path).Present);
    }

    // The cleaner takes out places only, and a vendor's own key could hold one under any name.
    [Fact]
    public void StripLocation_DropsAVendorKeyItDoesNotKnow()
    {
        using var temp = TestDirectory.Create();
        var path = Photo(temp, Video(location: true, vendorKey: "com.vendor.geo.latitude"), hdr: false);

        var result = MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps);

        Assert.False(result.MotionVideoRemoved);
        AssertVideo(File.ReadAllBytes(path), Video(location: false), hdr: false);
    }

    // The MP4's own boxes name the camera and dates, so only a location strip keeps the video.
    [Fact]
    public void StripCameraDetails_LeavesTheVideoOut_AndSaysWhy()
    {
        using var temp = TestDirectory.Create();
        var path = Photo(temp, Video(location: false), hdr: false, camera: true);

        var result = MetadataEditService.StripMetadata(path, MetadataStripCategory.DeviceInfo);

        Assert.True(result.MotionVideoRemoved);
        Assert.Contains("Make", result.RemovedTagNames);
        Assert.EndsWith(Strings.MainMotionVideoRemoved, result.Describe("Done"), StringComparison.Ordinal);
        AssertStill(File.ReadAllBytes(path));
        Assert.Null(MotionPhotoService.Detect(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rotate_TurnsIndexedMapAndKeepsTheExactLastVideo(bool hdr)
    {
        using var temp = TestDirectory.Create();
        var video = Video(location: true);
        var path = Photo(temp, video, hdr);

        var result = JpegTranTransformService.TryApplyExactRotation(path, LosslessJpegRotation.Rotate90, 128, 64, Runtime());

        Assert.True(result.Applied, result.Message);
        Assert.Null(result.DroppedParts);
        Assert.Equal(hdr, GainMapInspectionService.Inspect(path).Present);
        if (hdr)
        {
            var map = GainMapInspectionService.ExtractGainMap(path);
            Assert.NotNull(map);
            Assert.Equal((16, 32), (map.PixelWidth, map.PixelHeight));
        }
        var bytes = File.ReadAllBytes(path);
        AssertVideo(bytes, video, hdr);
        Assert.Equal((long)bytes.Length - video.Length, MotionPhotoService.Detect(path)?.VideoOffset);
    }

    [Theory]
    [InlineData(64, true)]
    [InlineData(16, false)]
    public void Crop_OnlyKeepsAMapThatCoversTheExactCrop(int left, bool keep)
    {
        using var temp = TestDirectory.Create();
        var video = Video(location: false);
        var path = Photo(temp, video, hdr: true);

        var result = JpegTranTransformService.TryApplyExactCrop(path, new PixelSelection(left, 0, 64, 64), 128, 64, Runtime());

        Assert.True(result.Applied, result.Message);
        Assert.Equal(keep ? null : Strings.MainJpegGainMapDropped, result.DroppedParts);
        Assert.Equal(keep, GainMapInspectionService.Inspect(path).Present);
        AssertVideo(File.ReadAllBytes(path), video, hdr: keep);
        if (keep)
        {
            var map = GainMapInspectionService.ExtractGainMap(path);
            Assert.NotNull(map);
            Assert.Equal((16, 16), (map.PixelWidth, map.PixelHeight));
        }
    }

    [Fact]
    public void Rotate_WrongVideoLengthIgnoresLegacyOffsetAndReportsTheLoss()
    {
        using var temp = TestDirectory.Create();
        var path = Photo(temp, Video(location: false), hdr: false, lengthError: 1);

        var result = JpegTranTransformService.TryApplyExactRotation(path, LosslessJpegRotation.Rotate90, 128, 64, Runtime());

        Assert.True(result.Applied, result.Message);
        Assert.Equal(Strings.MainJpegVideoDropped, result.DroppedParts);
        AssertStill(File.ReadAllBytes(path));
        Assert.Null(MotionPhotoService.Detect(path));
    }

    private static JpegTranRuntimeStatus Runtime()
    {
        var runtime = JpegTranRuntime.Inspect();
        Assert.SkipUnless(runtime.Available, "jpegtran isn't staged in this checkout.");
        return runtime;
    }

    private static List<XElement> Items(byte[] bytes) =>
        JpegMetadataRewriteTests.MainXmp(bytes).Descendants(Container + "Item").ToList();

    private static void AssertStill(byte[] bytes)
    {
        var xmp = JpegMetadataRewriteTests.MainXmp(bytes);
        Assert.Equal("0", xmp.Descendants().Attributes(Camera + "MotionPhoto").Single().Value);
        Assert.DoesNotContain("MicroVideo", xmp.ToString());
        Assert.DoesNotContain("MotionPhotoPresentationTimestampUs", xmp.ToString());
        Assert.DoesNotContain(Items(bytes), item => (string?)item.Attribute(Item + "Semantic") == "MotionPhoto");
    }

    private static void AssertVideo(byte[] bytes, byte[] video, bool hdr)
    {
        var items = Items(bytes);
        Assert.Equal(hdr ? 3 : 2, items.Count);
        Assert.Equal(0, (int?)items[0].Attribute(Item + "Padding"));
        Assert.Equal("MotionPhoto", (string?)items[^1].Attribute(Item + "Semantic"));
        Assert.Equal(video.Length, (int?)items[^1].Attribute(Item + "Length"));
        Assert.Equal(video, bytes[^video.Length..]);
        if (hdr)
        {
            var (start, length) = Assert.NotNull(GainMapInspectionService.FindSecondaryJpeg(bytes));
            Assert.Equal(start + length, bytes.Length - video.Length);
            Assert.Equal("GainMap", (string?)items[1].Attribute(Item + "Semantic"));
            Assert.Equal(length, (int?)items[1].Attribute(Item + "Length"));
        }
    }

    private static string Photo(TestDirectory temp, byte[] video, bool hdr, int lengthError = 0, bool camera = false)
    {
        static byte[] Segment(byte marker, byte[] data) =>
            [0xFF, marker, (byte)((data.Length + 2) >> 8), (byte)(data.Length + 2), .. data];
        static byte[] Xmp(string attributes, string elements = "") =>
            Segment(0xE1, [.. "http://ns.adobe.com/xap/1.0/\0"u8, .. JpegMetadataSamples.Xmp(attributes, elements)]);
        static string Entry(string semantic, string mime, int length) =>
            $"<rdf:li><Container:Item Item:Semantic=\"{semantic}\" Item:Mime=\"{mime}\" Item:Length=\"{length}\"/></rdf:li>";

        const string gain = "xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\" hdrgm:Version=\"1.0\"";
        var primary = UltraHdrFixture.Jpeg(MagickColors.SteelBlue, 128, 64);
        var plain = UltraHdrFixture.Jpeg(MagickColors.White, 32, 16);
        byte[] map = hdr ? [.. plain[..2], .. Xmp(gain + " xmlns:exif=\"http://ns.adobe.com/exif/1.0/\" exif:GPSLatitude=\"47,36.6N\""), .. plain[2..]] : [];
        var xmp = Xmp($"xmlns:GCamera=\"{Camera}\" xmlns:Container=\"{Container}\" xmlns:Item=\"{Item}\" " +
            $"GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoPresentationTimestampUs=\"1234\" GCamera:MicroVideoOffset=\"{video.Length}\" " +
            (hdr ? gain : ""), "<Container:Directory><rdf:Seq>" +
            "<rdf:li><Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\" Item:Padding=\"3\"/></rdf:li>" +
            (hdr ? Entry("GainMap", "image/jpeg", map.Length) : "") + Entry("MotionPhoto", "video/mp4", video.Length + lengthError) +
            "</rdf:Seq></Container:Directory>");
        byte[] index = [];
        if (hdr)
        {
            var size = primary.Length + xmp.Length + 4 + JpegMetadataRewriteTests.MultiPictureIndex(0, 0, 0).Length;
            var tiff = 20 + xmp.Length + 8;
            index = Segment(0xE2, JpegMetadataRewriteTests.MultiPictureIndex((uint)size, (uint)(size + 3 - tiff), (uint)map.Length));
        }
        var path = Path.Combine(temp.Path, "motion.jpg");
        // Only the plain fixture takes EXIF, since the index offsets above count the segments ahead of it.
        byte[] exif = camera && !hdr ? Segment(0xE1, JpegMetadataSamples.Exif(littleEndian: true, 128, 64)) : [];
        File.WriteAllBytes(path, [.. primary[..20], .. xmp, .. exif, .. index, .. primary[20..], 0, 0, 0, .. map, .. video]);
        return path;
    }

    // Build both the original and the exact expected rewrite, including the renumbered title.
    private static byte[] Video(bool location, bool wide = false, string? vendorKey = null)
    {
        static byte[] Number(int value)
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            return bytes;
        }
        static byte[] Box(string type, params byte[][] data)
        {
            var body = data.SelectMany(part => part).ToArray();
            return [.. Number(body.Length + 8), .. Encoding.Latin1.GetBytes(type), .. body];
        }
        static byte[] Value(int key, string text) =>
            Box(Encoding.Latin1.GetString(Number(key)), Box("data", Number(1), Number(0), Encoding.UTF8.GetBytes(text)));

        var title = location ? 2 : 1;
        var keys = Box("keys", Number(0), Number(title + (vendorKey is null ? 0 : 1)),
            location ? Box("mdta", "com.apple.quicktime.location.ISO6709"u8.ToArray()) : [],
            Box("mdta", "com.apple.quicktime.title"u8.ToArray()),
            vendorKey is null ? [] : Box("mdta", Encoding.UTF8.GetBytes(vendorKey)));
        var items = Box("ilst", location ? Value(1, "+47.6-122.3/") : [], Value(title, "Keep this"),
            vendorKey is null ? [] : Value(title + 1, "47.6"));
        var userData = Box("udta", location ? Box("©xyz", "+47.6-122.3/"u8.ToArray()) : [],
            location ? Box("loci", [1, 2]) : [], Box("meta", Number(0), keys, items));
        var type = Box("ftyp", "isom"u8.ToArray(), Number(0));
        byte[] Movie(int offset) => Box("moov", userData, Box("trak", Box("mdia", Box("minf", Box("stbl",
            Box(wide ? "co64" : "stco", Number(0), Number(1), wide ? Number(0) : [], Number(offset)))))));
        return [.. type, .. Movie(type.Length + Movie(0).Length + 8), .. Box("mdat", "original samples"u8.ToArray())];
    }
}
