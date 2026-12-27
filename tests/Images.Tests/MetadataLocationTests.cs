using System.Globalization;
using System.IO;
using System.Xml.Linq;
using ImageMagick;
using Images.Localization;
using Images.Services;

namespace Images.Tests;

/// <summary>Coordinates typed for a photo, written where cameras, maps and other editors read them.</summary>
public sealed class MetadataLocationTests
{
    private static readonly XNamespace Exif = "http://ns.adobe.com/exif/1.0/";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Write_Jpeg_PutsTheCoordinatesInTheExifGpsDirectory(bool littleEndian)
    {
        using var temp = TestDirectory.Create();
        var path = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 64, 48, littleEndian);
        var before = File.ReadAllBytes(path);

        JpegMetadataRewriteTests.Writer(temp.Path).Write(path, Location("45.5, -122.6"), "Details", "batch");

        Assert.Equal(JpegMetadataRewriteTests.PictureData(before), JpegMetadataRewriteTests.PictureData(File.ReadAllBytes(path)));
        using (var image = new MagickImage())
        {
            image.Ping(path);
            var exif = image.GetExifProfile()!;
            Assert.Equal(["45/1", "30/1", "0/10000"], Texts(exif.GetValue(ExifTag.GPSLatitude)!.Value));
            Assert.Equal("N", exif.GetValue(ExifTag.GPSLatitudeRef)?.Value);
            Assert.Equal(["122/1", "36/1", "0/10000"], Texts(exif.GetValue(ExifTag.GPSLongitude)!.Value));
            Assert.Equal("W", exif.GetValue(ExifTag.GPSLongitudeRef)?.Value);
            Assert.Equal(new byte[] { 2, 3, 0, 0 }, exif.GetValue(ExifTag.GPSVersionID)?.Value);
            Assert.Null(exif.GetValue(ExifTag.GPSAltitude));
            Assert.Equal("A camera maker", exif.GetValue(ExifTag.Make)?.Value);
            Assert.Equal("2026:07:04 09:30:00", exif.GetValue(ExifTag.DateTimeOriginal)?.Value);
        }

        Assert.Contains(ImageMetadataService.Read(path).Rows, row => row.Label == Strings.MetadataGps && row.Value == Shown(45.5, -122.6));
        Assert.Equal("45.5, -122.6", MetadataWriteService.Read(path)[MetadataField.Location]);
        var xmp = JpegMetadataRewriteTests.MainXmp(File.ReadAllBytes(path));
        Assert.Equal("45,30.0000000N", xmp.Descendants(Exif + "GPSLatitude").Single().Value);
        Assert.Equal("122,36.0000000W", xmp.Descendants(Exif + "GPSLongitude").Single().Value);
    }

    [Theory]
    [InlineData("-33.856784, 151.215297, 58.25", -33.856784, 151.215297, 58.25)]
    [InlineData("64.126521 -21.817439 -12.5 m", 64.126521, -21.817439, -12.5)]
    [InlineData("0.000001; -0.000001", 0.000001, -0.000001, double.NaN)]
    [InlineData("-89.999999, 179.999999", -89.999999, 179.999999, double.NaN)]
    public void Write_Jpeg_CoordinatesComeBackWithinAMillionthOfADegree(string typed, double latitude, double longitude, double altitude)
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "photo.jpg");
        File.WriteAllBytes(path, JpegMetadataRewriteTests.Jpeg());

        JpegMetadataRewriteTests.Writer(temp.Path).Write(path, Location(typed), "Details", "batch");

        using var image = new MagickImage();
        image.Ping(path);
        var exif = image.GetExifProfile()!;
        Near(latitude, Degrees(exif.GetValue(ExifTag.GPSLatitude)!.Value, exif.GetValue(ExifTag.GPSLatitudeRef)!.Value));
        Near(longitude, Degrees(exif.GetValue(ExifTag.GPSLongitude)!.Value, exif.GetValue(ExifTag.GPSLongitudeRef)!.Value));
        if (double.IsNaN(altitude))
        {
            Assert.Null(exif.GetValue(ExifTag.GPSAltitude));
        }
        else
        {
            Assert.Equal(Math.Abs(altitude), exif.GetValue(ExifTag.GPSAltitude)!.Value.ToDouble(), 6);
            Assert.Equal(altitude < 0 ? 1 : 0, exif.GetValue(ExifTag.GPSAltitudeRef)!.Value);
        }

        Assert.Contains(ImageMetadataService.Read(path).Rows, row => row.Label == Strings.MetadataGps && row.Value == Shown(latitude, longitude));
        Assert.True(GpsText.TryParse(MetadataWriteService.Read(path)[MetadataField.Location], out var read));
        Near(latitude, read.Latitude);
        Near(longitude, read.Longitude);
    }

    [Fact]
    public void Clear_Jpeg_RemovesTheGpsDirectory_AndUndoBringsItBack()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "sydney.jpg");
        File.WriteAllBytes(path, JpegMetadataRewriteTests.Jpeg((0xE1, ExifWithLocation(littleEndian: false))));
        var original = File.ReadAllBytes(path);
        Assert.Equal("-33.856778, 151.215333", MetadataWriteService.Read(path)[MetadataField.Location]);
        var writer = JpegMetadataRewriteTests.Writer(temp.Path);

        Assert.True(writer.Write(path, Location(""), "Details", "clear").Changed);

        Assert.False(MetadataWriteService.Read(path).ContainsKey(MetadataField.Location));
        Assert.Null(ExifDirectoryEditor.Read(ExifOf(path), ExifDirectory.Main, 0x8825));
        Assert.DoesNotContain(ImageMetadataService.Read(path).Rows, row => row.Label == Strings.MetadataGps);
        using (var image = new MagickImage())
        {
            image.Ping(path);
            Assert.Equal("A camera maker", image.GetExifProfile()?.GetValue(ExifTag.Make)?.Value);
        }

        Assert.Equal((1, 0), writer.Undo("clear"));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal("-33.856778, 151.215333", MetadataWriteService.Read(path)[MetadataField.Location]);
    }

    [Fact]
    public void Undo_OfTheFirstLocation_LeavesTheJpegWithoutOne()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "photo.jpg");
        File.WriteAllBytes(path, JpegMetadataRewriteTests.Jpeg());
        var original = File.ReadAllBytes(path);
        var writer = JpegMetadataRewriteTests.Writer(temp.Path);

        writer.Write(path, Location("45.5, -122.6"), "Details", "first");
        Assert.Contains(ImageMetadataService.Read(path).Rows, row => row.Label == Strings.MetadataGps);
        writer.Undo("first");

        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.False(MetadataWriteService.Read(path).ContainsKey(MetadataField.Location));
        Assert.DoesNotContain(ImageMetadataService.Read(path).Rows, row => row.Label == Strings.MetadataGps);
    }

    [Fact]
    public void Write_Raw_PutsTheCoordinatesInASidecar_AndUndoRemovesIt()
    {
        using var temp = TestDirectory.Create();
        var raw = Path.Combine(temp.Path, "IMG_0001.CR2");
        File.WriteAllText(raw, "raw");
        var writer = JpegMetadataRewriteTests.Writer(temp.Path);

        writer.Write(raw, Location("45.5, -122.6, 30 m"), "Details", "batch");

        Assert.Equal("raw", File.ReadAllText(raw));
        var sidecar = XDocument.Load(raw + ".xmp");
        Assert.Equal("2.3.0.0", sidecar.Descendants(Exif + "GPSVersionID").Single().Value);
        Assert.Equal("45,30.0000000N", sidecar.Descendants(Exif + "GPSLatitude").Single().Value);
        Assert.Equal("122,36.0000000W", sidecar.Descendants(Exif + "GPSLongitude").Single().Value);
        Assert.Equal("3000/100", sidecar.Descendants(Exif + "GPSAltitude").Single().Value);
        Assert.Equal("0", sidecar.Descendants(Exif + "GPSAltitudeRef").Single().Value);
        Assert.Equal("45.5, -122.6, 30", MetadataWriteService.Read(raw)[MetadataField.Location]);

        writer.Undo("batch");

        Assert.False(File.Exists(raw + ".xmp"));
        Assert.False(MetadataWriteService.Read(raw).ContainsKey(MetadataField.Location));
    }

    [Fact]
    public void Write_LightroomSidecar_ReplacesItsLocationAndKeepsTheRest()
    {
        using var temp = TestDirectory.Create();
        var raw = Path.Combine(temp.Path, "IMG_0002.CR2");
        File.WriteAllText(raw, "raw");
        var sidecar = Path.Combine(temp.Path, "IMG_0002.xmp");
        File.WriteAllText(sidecar, """
            <x:xmpmeta xmlns:x="adobe:ns:meta/" x:xmptk="Adobe XMP Core 7.0">
             <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
              <rdf:Description rdf:about=""
                xmlns:exif="http://ns.adobe.com/exif/1.0/"
                xmlns:crs="http://ns.adobe.com/camera-raw-settings/1.0/"
               exif:GPSVersionID="2.2.0.0"
               exif:GPSLatitude="45,30.6N"
               exif:GPSLongitude="122,36.12W"
               exif:GPSAltitudeRef="0"
               exif:GPSAltitude="1250/10"
               crs:Exposure2012="+0.35"/>
             </rdf:RDF>
            </x:xmpmeta>
            """);
        Assert.Equal("45.51, -122.602, 125", MetadataWriteService.Read(raw)[MetadataField.Location]);

        JpegMetadataRewriteTests.Writer(temp.Path).Write(raw, Location("45.5, -122.6"), "Details", "batch");

        Assert.False(File.Exists(raw + ".xmp"));
        var document = XDocument.Load(sidecar);
        Assert.Equal(["45,30.0000000N"], Named(document, "GPSLatitude"));
        Assert.Equal(["122,36.0000000W"], Named(document, "GPSLongitude"));
        Assert.Equal(["2.3.0.0"], Named(document, "GPSVersionID"));
        Assert.Empty(Named(document, "GPSAltitude"));
        Assert.Empty(Named(document, "GPSAltitudeRef"));
        Assert.Contains("crs:Exposure2012=\"+0.35\"", File.ReadAllText(sidecar));
        Assert.Equal("45.5, -122.6", MetadataWriteService.Read(raw)[MetadataField.Location]);
    }

    [Theory]
    [InlineData("45.5, -122.6", "45.5, -122.6")]
    [InlineData(" 45.5 -122.6 ", "45.5, -122.6")]
    [InlineData("45.5;-122.6", "45.5, -122.6")]
    [InlineData("-33.8567844, 151.2152967", "-33.856784, 151.215297")]
    [InlineData("45.5, -122.6, 30 m", "45.5, -122.6, 30")]
    [InlineData("45.5, -122.6, -12.5m", "45.5, -122.6, -12.5")]
    [InlineData("90, -180", "90, -180")]
    [InlineData("91, 0", "")]
    [InlineData("45, 181", "")]
    [InlineData("NaN, 0", "")]
    [InlineData("45, Infinity", "")]
    [InlineData("45.5", "")]
    [InlineData("45,5, -122,6", "")]
    [InlineData("Portland", "")]
    public void Location_IsStoredInDegreesAndOnlyWhenImagesCanReadIt(string typed, string stored)
    {
        Assert.Equal(stored, MetadataFields.Normalize(MetadataField.Location, typed));
        Assert.Equal(stored.Length > 0, MetadataFields.IsValid(MetadataField.Location, typed));
    }

    [Fact]
    public void Write_MovesThePhotoOnTheCatalogMap_AndUndoMovesItBack()
    {
        using var temp = TestDirectory.Create();
        var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var jpeg = Path.Combine(photos, "sydney.jpg");
        File.WriteAllBytes(jpeg, JpegMetadataRewriteTests.Jpeg((0xE1, ExifWithLocation(littleEndian: true))));
        var png = Path.Combine(photos, "plain.png");
        using (var image = new MagickImage(MagickColors.Gold, 16, 8))
            image.Write(png);
        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        catalog.Rebuild([photos]);
        At(catalog, jpeg, -33.856778, 151.215333);
        Assert.False(catalog.GetByPath(png)!.ExifFacts.HasGeo);
        var writer = new MetadataWriteService(
            new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery")),
            JpegMetadataRewriteTests.Backup(temp.Path),
            () => catalog);

        writer.Write(jpeg, Location("45.5, -122.6"), "Details", "jpeg");
        writer.Write(png, Location("45.5, -122.6"), "Details", "png");

        At(catalog, jpeg, 45.5, -122.6);
        At(catalog, png, 45.5, -122.6);

        writer.Undo("jpeg");
        writer.Undo("png");

        At(catalog, jpeg, -33.856778, 151.215333);
        Assert.False(catalog.GetByPath(png)!.ExifFacts.HasGeo);
    }

    [Fact]
    public void Rebuild_PlacesAPhotoWhoseSidecarHoldsTheLocation()
    {
        using var temp = TestDirectory.Create();
        var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var png = Path.Combine(photos, "plain.png");
        using (var image = new MagickImage(MagickColors.Gold, 16, 8))
            image.Write(png);
        JpegMetadataRewriteTests.Writer(temp.Path).Write(png, Location("45.5, -122.6"), "Details", "batch");

        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        catalog.Rebuild([photos]);

        At(catalog, png, 45.5, -122.6);
    }

    // V140-245: Strip location rewrites a JPEG outside this service; the catalog pin still goes, and
    // Undo of the same group brings it back.
    [Fact]
    public void RecordLocationChange_ClearsTheCatalogPinAfterAJpegStrip_AndUndoPutsItBack()
    {
        using var temp = TestDirectory.Create();
        var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var jpeg = Path.Combine(photos, "sydney.jpg");
        File.WriteAllBytes(jpeg, JpegMetadataRewriteTests.Jpeg((0xE1, ExifWithLocation(littleEndian: true))));
        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        catalog.Rebuild([photos]);
        At(catalog, jpeg, -33.856778, 151.215333);
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var backup = JpegMetadataRewriteTests.Backup(temp.Path);
        var writer = new MetadataWriteService(recovery, backup, () => catalog);

        string? copy = null;
        Assert.True(MetadataEditService.StripGpsMetadata(jpeg, () => copy = backup(jpeg)) > 0);
        recovery.RecordWriteback(jpeg, "Strip location", "sydney.jpg", copy, "strip");
        writer.RecordLocationChange(jpeg, "strip");
        Assert.False(catalog.GetByPath(jpeg)!.ExifFacts.HasGeo);

        Assert.Equal((1, 0), writer.Undo("strip"));
        At(catalog, jpeg, -33.856778, 151.215333);
    }

    internal static Dictionary<MetadataField, string> Location(string value)
        => new() { [MetadataField.Location] = value };

    /// <summary>A camera's EXIF data: 33° 51' 24.4" S, 151° 12' 55.2" E, Sydney.</summary>
    internal static byte[] ExifWithLocation(bool littleEndian)
    {
        var exif = new JpegMetadataSamples.ExifBuilder(littleEndian);
        var location = exif.AddDirectory(0,
            (0x0001, 2, "S\0"u8.ToArray()),
            (0x0002, 5, [.. exif.Long(33), .. exif.Long(1), .. exif.Long(51), .. exif.Long(1), .. exif.Long(244), .. exif.Long(10)]),
            (0x0003, 2, "E\0"u8.ToArray()),
            (0x0004, 5, [.. exif.Long(151), .. exif.Long(1), .. exif.Long(12), .. exif.Long(1), .. exif.Long(552), .. exif.Long(10)]));
        return exif.Build(exif.AddDirectory(0,
            (0x010F, 2, "A camera maker\0"u8.ToArray()),
            (0x8825, 4, exif.Long(location))));
    }

    private static byte[]? ExifOf(string path)
    {
        using var stream = File.OpenRead(path);
        return JpegMetadataSegments.ReadDescriptive(stream).Exif;
    }

    private static IEnumerable<string> Named(XDocument document, string name)
        => document.Descendants().Attributes(Exif + name).Select(attribute => attribute.Value)
            .Concat(document.Descendants(Exif + name).Select(element => element.Value));

    private static string[] Texts(Rational[] values)
        => [.. values.Select(value => $"{value.Numerator}/{value.Denominator}")];

    private static double Degrees(Rational[] dms, string reference)
        => (dms[0].ToDouble() + dms[1].ToDouble() / 60 + dms[2].ToDouble() / 3600) * (reference is "S" or "W" ? -1 : 1);

    // The panel's row, in the culture the app shows it in.
    private static string Shown(double latitude, double longitude)
        => string.Format(CultureInfo.CurrentCulture, "{0:0.000000}, {1:0.000000}", latitude, longitude);

    private static void Near(double expected, double actual)
        => Assert.InRange(Math.Abs(expected - actual), 0, 1e-6);

    internal static void At(CatalogService catalog, string path, double latitude, double longitude)
    {
        var facts = catalog.GetByPath(path)!.ExifFacts;
        Near(latitude, facts.Latitude!.Value);
        Near(longitude, facts.Longitude!.Value);
    }
}
