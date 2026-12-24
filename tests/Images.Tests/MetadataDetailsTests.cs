using System.Globalization;
using System.IO;
using System.Xml.Linq;
using ImageMagick;
using Images.Localization;
using Images.Services;

namespace Images.Tests;

/// <summary>Title, keywords, place and date of one photo, written where other programs read them.</summary>
public sealed class MetadataDetailsTests
{
    private static readonly Dictionary<MetadataField, string> Details = new()
    {
        [MetadataField.Title] = "Harbor at dawn",
        [MetadataField.Description] = "Boats leaving\nthe harbor",
        [MetadataField.Keywords] = "harbor, boats, dawn",
        [MetadataField.Creator] = "Ana Lima",
        [MetadataField.Copyright] = "© 2026 Ana Lima",
        [MetadataField.City] = "Portland",
        [MetadataField.State] = "Maine",
        [MetadataField.Country] = "United States",
        [MetadataField.CaptureDate] = "2026-07-04 09:30:15 +02:00"
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Write_Jpeg_PutsEveryDetailWhereCamerasAndEditorsReadIt(bool littleEndian)
    {
        using var temp = TestDirectory.Create();
        var path = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 64, 48, littleEndian);
        var before = File.ReadAllBytes(path);

        JpegMetadataRewriteTests.Writer(temp.Path).Write(path, Details, "Details", "batch");

        var values = MetadataWriteService.Read(path);
        Assert.Equal(Normalized(Details), values);
        Assert.Equal("2026-07-04T09:30:15+02:00", values[MetadataField.CaptureDate]);
        Assert.Equal(JpegMetadataRewriteTests.PictureData(before), JpegMetadataRewriteTests.PictureData(File.ReadAllBytes(path)));

        using var image = new MagickImage();
        image.Ping(path);
        var exif = image.GetExifProfile()!;
        Assert.Equal("2026:07:04 09:30:15", exif.GetValue(ExifTag.DateTimeOriginal)?.Value);
        Assert.Equal("+02:00", exif.GetValue(ExifTag.OffsetTimeOriginal)?.Value);
        Assert.Equal("A camera maker", exif.GetValue(ExifTag.Make)?.Value);
        Assert.NotNull(exif.GetValue(ExifTag.GPSLatitude));

        var iptc = image.GetIptcProfile()!;
        Assert.Equal("Harbor at dawn", iptc.GetValue(IptcTag.Title)?.Value);
        Assert.Equal(["harbor", "boats", "dawn"], iptc.GetAllValues(IptcTag.Keyword).Select(value => value.Value));
        Assert.Equal("Portland", iptc.GetValue(IptcTag.City)?.Value);
        Assert.Equal("Maine", iptc.GetValue(IptcTag.ProvinceState)?.Value);
        Assert.Equal("United States", iptc.GetValue(IptcTag.Country)?.Value);
        Assert.Equal("20260704", iptc.GetValue(IptcTag.CreatedDate)?.Value);
        Assert.Equal("093015+0200", iptc.GetValue(IptcTag.CreatedTime)?.Value);

        var taken = MetadataDate.TryFromExif("2026:07:04 09:30:15", "+02:00").ToDisplay(CultureInfo.CurrentCulture);
        Assert.Contains(ImageMetadataService.Read(path).Rows, row => row.Label == Strings.MetadataCaptured && row.Value == taken);
    }

    [Fact]
    public void Write_Jpeg_KeepsEveryExistingByteOfTheExifData()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "photo.jpg");
        var exif = new JpegMetadataSamples.ExifBuilder(littleEndian: true);
        var makerNote = "MAKER\0offsets into this data"u8.ToArray();
        var details = exif.AddDirectory(0,
            (0x9003, 2, "2020:01:02 03:04:05\0"u8.ToArray()),
            (0x927C, 7, makerNote));
        var original = exif.Build(exif.AddDirectory(0,
            (0x010F, 2, "A camera maker\0"u8.ToArray()),
            (0x013B, 2, "Old name\0"u8.ToArray()),
            (0x8298, 2, "Old notice\0"u8.ToArray()),
            (0x8769, 4, exif.Long(details))));
        File.WriteAllBytes(path, JpegMetadataRewriteTests.Jpeg((0xE1, original)));

        JpegMetadataRewriteTests.Writer(temp.Path).Write(path, new Dictionary<MetadataField, string>
        {
            [MetadataField.Creator] = "Ana Lima",
            [MetadataField.Copyright] = "",
            [MetadataField.CaptureDate] = "2026-07-04 09:30"
        }, "Details", "batch");

        byte[] written;
        using (var stream = File.OpenRead(path))
            written = JpegMetadataSegments.ReadDescriptive(stream).Exif!;
        // Only the pointer to the main directory moved; maker notes find their data where it was.
        Assert.Equal(original.AsSpan(6 + 8).ToArray(), written.AsSpan(6 + 8, original.Length - 6 - 8).ToArray());
        using var image = new MagickImage();
        image.Ping(path);
        var profile = image.GetExifProfile()!;
        Assert.Equal("Ana Lima", profile.GetValue(ExifTag.Artist)?.Value);
        Assert.Null(profile.GetValue(ExifTag.Copyright));
        Assert.Equal("2026:07:04 09:30:00", profile.GetValue(ExifTag.DateTimeOriginal)?.Value);
        Assert.Equal("A camera maker", profile.GetValue(ExifTag.Make)?.Value);
    }

    [Fact]
    public void Write_JpegWithoutExif_AddsItForTheDate()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "photo.jpg");
        File.WriteAllBytes(path, JpegMetadataRewriteTests.Jpeg());

        JpegMetadataRewriteTests.Writer(temp.Path).Write(path, new Dictionary<MetadataField, string> { [MetadataField.CaptureDate] = "2026-07-04 09:30" }, "Details", "batch");

        using var image = new MagickImage();
        image.Ping(path);
        Assert.Equal("2026:07:04 09:30:00", image.GetExifProfile()?.GetValue(ExifTag.DateTimeOriginal)?.Value);
        Assert.Null(image.GetExifProfile()?.GetValue(ExifTag.OffsetTimeOriginal));
        Assert.Equal("2026-07-04T09:30:00", MetadataWriteService.Read(path)[MetadataField.CaptureDate]);
    }

    [Fact]
    public void Write_LightroomSidecar_ChangesOnlyTheFieldsAndKeepsTheDevelopSettings()
    {
        using var temp = TestDirectory.Create();
        var raw = Path.Combine(temp.Path, "IMG_0001.CR2");
        File.WriteAllText(raw, "raw");
        var sidecar = Path.Combine(temp.Path, "IMG_0001.xmp");
        File.WriteAllText(sidecar, """
            <x:xmpmeta xmlns:x="adobe:ns:meta/" x:xmptk="Adobe XMP Core 7.0">
             <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
              <rdf:Description rdf:about=""
                xmlns:xmp="http://ns.adobe.com/xap/1.0/"
                xmlns:photoshop="http://ns.adobe.com/photoshop/1.0/"
                xmlns:exif="http://ns.adobe.com/exif/1.0/"
                xmlns:crs="http://ns.adobe.com/camera-raw-settings/1.0/"
                xmlns:dc="http://purl.org/dc/elements/1.1/"
                xmlns:lr="http://ns.adobe.com/lightroom/1.0/"
               xmp:Rating="3"
               photoshop:City="Portland"
               photoshop:DateCreated="2026-07-04T09:30:00"
               exif:DateTimeOriginal="2026-07-04T09:30:00"
               crs:Exposure2012="+0.35">
               <dc:title><rdf:Alt><rdf:li xml:lang="x-default">Harbor</rdf:li></rdf:Alt></dc:title>
               <dc:subject><rdf:Bag><rdf:li>Portland</rdf:li><rdf:li>beach</rdf:li></rdf:Bag></dc:subject>
               <lr:hierarchicalSubject><rdf:Bag><rdf:li>Places|Portland</rdf:li><rdf:li>Trips|beach</rdf:li></rdf:Bag></lr:hierarchicalSubject>
              </rdf:Description>
             </rdf:RDF>
            </x:xmpmeta>
            """);

        var values = MetadataWriteService.Read(raw);
        Assert.Equal("Harbor", values[MetadataField.Title]);
        Assert.Equal("Portland, beach", values[MetadataField.Keywords]);
        Assert.Equal("Portland", values[MetadataField.City]);
        Assert.Equal("2026-07-04T09:30:00", values[MetadataField.CaptureDate]);

        JpegMetadataRewriteTests.Writer(temp.Path).Write(raw, new Dictionary<MetadataField, string>
        {
            [MetadataField.Keywords] = "Portland, coast",
            [MetadataField.City] = "Salem",
            [MetadataField.CaptureDate] = "2026-07-05 10:00"
        }, "Details", "batch");

        Assert.False(File.Exists(raw + ".xmp"));
        var text = File.ReadAllText(sidecar);
        Assert.Contains("crs:Exposure2012=\"+0.35\"", text);
        Assert.Contains("xmp:Rating=\"3\"", text);
        var document = XDocument.Parse(text);
        XNamespace lr = "http://ns.adobe.com/lightroom/1.0/";
        Assert.Equal(["Places|Portland"], document.Descendants(lr + "hierarchicalSubject").Descendants(MetadataFields.Rdf + "li").Select(item => item.Value));
        Assert.DoesNotContain("2026-07-04T09:30:00", text);
        var after = MetadataWriteService.Read(raw);
        Assert.Equal("Portland, coast", after[MetadataField.Keywords]);
        Assert.Equal("Salem", after[MetadataField.City]);
        Assert.Equal("2026-07-05T10:00:00", after[MetadataField.CaptureDate]);
        Assert.Equal("Harbor", after[MetadataField.Title]);
    }

    [Fact]
    public void Write_DigiKamSidecar_ChangesOnlyTheFieldsAndKeepsTheTagTree()
    {
        using var temp = TestDirectory.Create();
        var raw = Path.Combine(temp.Path, "DSC_0002.NEF");
        File.WriteAllText(raw, "raw");
        var sidecar = raw + ".xmp";
        File.WriteAllText(sidecar, """
            <?xml version="1.0" encoding="UTF-8"?>
            <x:xmpmeta xmlns:x="adobe:ns:meta/" x:xmptk="XMP Core 4.4.0-Exiv2">
             <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
              <rdf:Description rdf:about=""
                xmlns:digiKam="http://www.digikam.org/ns/1.0/"
                xmlns:dc="http://purl.org/dc/elements/1.1/"
                xmlns:photoshop="http://ns.adobe.com/photoshop/1.0/"
                xmlns:xmp="http://ns.adobe.com/xap/1.0/"
               digiKam:ColorLabel="3"
               xmp:Rating="4">
               <digiKam:TagsList><rdf:Seq><rdf:li>Places/Lisbon</rdf:li><rdf:li>People/Ana</rdf:li></rdf:Seq></digiKam:TagsList>
               <dc:subject><rdf:Bag><rdf:li>Lisbon</rdf:li><rdf:li>Ana</rdf:li></rdf:Bag></dc:subject>
               <dc:description><rdf:Alt><rdf:li xml:lang="x-default">Tram 28</rdf:li><rdf:li xml:lang="pt-PT">Elétrico 28</rdf:li></rdf:Alt></dc:description>
               <photoshop:Country>Portugal</photoshop:Country>
              </rdf:Description>
             </rdf:RDF>
            </x:xmpmeta>
            """);

        Assert.Equal("Tram 28", MetadataWriteService.Read(raw)[MetadataField.Description]);

        JpegMetadataRewriteTests.Writer(temp.Path).Write(raw, new Dictionary<MetadataField, string>
        {
            [MetadataField.Keywords] = "Lisbon",
            [MetadataField.Description] = "Tram 28 at night",
            [MetadataField.Country] = "",
            [MetadataField.Title] = "Night tram"
        }, "Details", "batch");

        var document = XDocument.Load(sidecar);
        XNamespace digiKam = "http://www.digikam.org/ns/1.0/";
        Assert.Equal(["Places/Lisbon"], document.Descendants(digiKam + "TagsList").Descendants(MetadataFields.Rdf + "li").Select(item => item.Value));
        Assert.Equal(["Tram 28 at night", "Elétrico 28"], document.Descendants(MetadataFields.Dc + "description").Descendants(MetadataFields.Rdf + "li").Select(item => item.Value));
        Assert.Contains("digiKam:ColorLabel=\"3\"", File.ReadAllText(sidecar));
        var values = MetadataWriteService.Read(raw);
        Assert.Equal("Lisbon", values[MetadataField.Keywords]);
        Assert.Equal("Night tram", values[MetadataField.Title]);
        Assert.False(values.ContainsKey(MetadataField.Country));
    }

    [Theory]
    [InlineData("2026-07-04", "2026-07-04T00:00:00")]
    [InlineData("2026-07-04 9:05", "2026-07-04T09:05:00")]
    [InlineData("2026:07:04 09:30:15", "2026-07-04T09:30:15")]
    [InlineData("2026-07-04T09:30:15.25-05:30", "2026-07-04T09:30:15-05:30")]
    [InlineData("2026-07-04T09:30:15Z", "2026-07-04T09:30:15+00:00")]
    [InlineData("2026-02-30 10:00", "")]
    [InlineData("2026-07-04 24:00", "")]
    [InlineData("July 4", "")]
    public void CaptureDate_IsStoredTheWayXmpWritesDates(string typed, string stored)
    {
        Assert.Equal(stored, MetadataFields.Normalize(MetadataField.CaptureDate, typed));
        Assert.Equal(stored.Length > 0, MetadataFields.IsValid(MetadataField.CaptureDate, typed));
    }

    [Fact]
    public void Write_SameDetailsAgain_LeavesTheJpegAlone()
    {
        using var temp = TestDirectory.Create();
        var path = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 32, 32);
        var writer = JpegMetadataRewriteTests.Writer(temp.Path);
        writer.Write(path, Details, "Details", "one");
        var written = File.ReadAllBytes(path);

        Assert.False(writer.Write(path, Details, "Details", "two").Changed);
        Assert.Equal(written, File.ReadAllBytes(path));
    }

    [Fact]
    public void Write_PhotoThatIsGone_WritesNoSidecar()
    {
        using var temp = TestDirectory.Create();
        var raw = Path.Combine(temp.Path, "gone.cr2");

        Assert.Throws<FileNotFoundException>(() => JpegMetadataRewriteTests.Writer(temp.Path).Write(raw, Details, "Details", "batch"));
        Assert.False(File.Exists(raw + ".xmp"));
    }

    private static Dictionary<MetadataField, string> Normalized(Dictionary<MetadataField, string> values)
        => values.ToDictionary(value => value.Key, value => MetadataFields.Normalize(value.Key, value.Value));
}
