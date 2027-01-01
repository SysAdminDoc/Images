using System.IO;
using System.Xml.Linq;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class MetadataEditServiceTests
{
    [Fact]
    public void StripMetadata_GpsCategory_RemovesGpsTags()
    {
        using var image = CreateImageWithExif();

        var result = MetadataEditService.StripMetadata(image, MetadataStripCategory.Gps);

        Assert.True(result.RemovedCount > 0);
        Assert.All(result.RemovedTagNames, name =>
            Assert.StartsWith("Gps", name, StringComparison.OrdinalIgnoreCase));
    }

    // The photo was moved while the strip ran. Writing it back under its old name would report a
    // success while the moved copy still holds the location.
    [Fact]
    public void StripMetadata_WhenThePhotoMovesBeforeTheWrite_FailsAndLeavesItMoved()
    {
        using var temp = TestDirectory.Create();
        var photo = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 64, 48);
        var moved = Path.Combine(temp.Path, "moved.jpg");
        var before = File.ReadAllBytes(photo);

        Assert.Throws<FileNotFoundException>(() => MetadataEditService.StripMetadata(photo, MetadataStripCategory.Gps, () => File.Move(photo, moved)));

        Assert.False(File.Exists(photo));
        Assert.Equal(before, File.ReadAllBytes(moved));
        Assert.Empty(Directory.GetFiles(temp.Path, ".images-*"));
    }

    [Fact]
    public void StripMetadata_WhenAJpegsPictureIndexPointsPastTheEnd_LeavesTheFileAsItWas()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "broken-index.jpg");
        var jpeg = JpegMetadataRewriteTests.Jpeg(
            (0xE1, JpegMetadataSamples.Exif(littleEndian: true, 16, 16)),
            (0xE2, JpegMetadataRewriteTests.MultiPictureIndex(1000, 0x7FFF_0000, 500)));
        File.WriteAllBytes(path, jpeg);

        var error = Assert.Throws<InPlaceEditRefusedException>(() => MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps));

        Assert.Equal(Images.Localization.Strings.MetadataStripJpegUnreadable, error.Message);
        Assert.Equal(jpeg, File.ReadAllBytes(path));
    }

    [Fact]
    public void StripMetadata_DeviceInfo_RemovesDeviceTags()
    {
        using var image = CreateImageWithExif();

        var result = MetadataEditService.StripMetadata(image, MetadataStripCategory.DeviceInfo);

        Assert.True(result.RemovedCount > 0);
        Assert.Contains(result.RemovedTagNames, n => n == "Make" || n == "Model");
    }

    [Fact]
    public void StripMetadata_None_RemovesNothing()
    {
        using var image = CreateImageWithExif();

        var result = MetadataEditService.StripMetadata(image, MetadataStripCategory.None);

        Assert.Equal(0, result.RemovedCount);
        Assert.Empty(result.RemovedTagNames);
    }

    [Fact]
    public void StripMetadata_All_RemovesAllRecognizedCategories()
    {
        using var image = CreateImageWithExif();

        var result = MetadataEditService.StripMetadata(image, MetadataStripCategory.All);

        Assert.True(result.RemovedCount > 0);
    }

    [Fact]
    public void StripMetadata_FilePath_WritesBackInPlace()
    {
        using var temp = TestDirectory.Create();
        var path = WriteImageWithExif(temp.Path, "tagged.jpg");

        var result = MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps);

        Assert.True(result.RemovedCount > 0);
        Assert.True(File.Exists(path));

        // Verify GPS tags are actually gone from the file
        using var reloaded = new MagickImage(path);
        var exif = reloaded.GetExifProfile();
        if (exif is not null)
        {
            Assert.DoesNotContain(exif.Values, v =>
                v.Tag.ToString().StartsWith("Gps", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void StripMetadata_WithKeepModifiedDateOn_LeavesTheFilesDateAlone()
    {
        using var temp = TestDirectory.Create();
        var path = WriteImageWithExif(temp.Path, "tagged.jpg");
        var old = new DateTime(2019, 5, 4, 3, 2, 1, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, old);

        ModifiedDatePolicy.TestOverride.Value = true;
        try
        {
            Assert.True(MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps).RemovedCount > 0);
        }
        finally
        {
            ModifiedDatePolicy.TestOverride.Value = null;
        }

        Assert.Equal(old.Ticks / TimeSpan.TicksPerSecond, File.GetLastWriteTimeUtc(path).Ticks / TimeSpan.TicksPerSecond);
    }

    // V140-348: the write is finished before the date is set, so a date that can't be set doesn't
    // turn it into a failure.
    [Fact]
    public void StripMetadata_WhenTheDateCantBeSetAfterwards_StillReportsTheStrip()
    {
        using var temp = TestDirectory.Create();
        var path = WriteImageWithExif(temp.Path, "tagged.jpg");
        var before = File.ReadAllBytes(path);

        ModifiedDatePolicy.SetLastWriteForTests.Value = (_, _) => throw new IOException("The file is in use.");
        try
        {
            Assert.True(MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps).RemovedCount > 0);
        }
        finally
        {
            ModifiedDatePolicy.SetLastWriteForTests.Value = null;
        }

        Assert.NotEqual(before, File.ReadAllBytes(path));
    }

    // V140-349: a JPEG with a second XMP packet behind the first loses the location from both.
    [Fact]
    public void StripMetadata_Gps_RemovesTheLocationFromEveryXmpPacket()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "two-packets.jpg");
        byte[] header = [.. "http://ns.adobe.com/xap/1.0/\0"u8];
        byte[] Packet(string city) => [.. header, .. JpegMetadataSamples.Xmp(
            $"xmlns:exif=\"http://ns.adobe.com/exif/1.0/\" exif:GPSLatitude=\"27,20.5N\" xmlns:photoshop=\"http://ns.adobe.com/photoshop/1.0/\" photoshop:City=\"{city}\"")];
        File.WriteAllBytes(path, JpegMetadataRewriteTests.Jpeg((0xE1, Packet("Sarasota")), (0xE1, Packet("Venice"))));

        MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps);

        var text = System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(path));
        Assert.DoesNotContain("GPSLatitude", text, StringComparison.Ordinal);
        Assert.Equal(2, CountOf(text, "http://ns.adobe.com/xap/1.0/\0"));

        static int CountOf(string text, string value)
        {
            var count = 0;
            for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + 1, StringComparison.Ordinal))
                count++;
            return count;
        }
    }

    [Fact]
    public void StripMetadata_FilePath_RemovesExifThatHeldOnlyTheLocation()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "phone.jpg");
        using (var image = new MagickImage(MagickColors.Blue, 8, 8) { Format = MagickFormat.Jpeg })
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.GPSLatitude, [new Rational(47, 1), new Rational(36, 1), new Rational(0, 1)]);
            exif.SetValue(ExifTag.GPSLatitudeRef, "N");
            exif.SetValue(ExifTag.GPSLongitude, [new Rational(122, 1), new Rational(19, 1), new Rational(0, 1)]);
            exif.SetValue(ExifTag.GPSLongitudeRef, "W");
            image.SetProfile(exif);
            image.Write(path);
        }

        Assert.Equal(4, MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps).RemovedCount);

        using var reloaded = new MagickImage(path);
        Assert.Empty(reloaded.GetExifProfile()?.Values.Where(value => value.Tag.ToString().StartsWith("GPS", StringComparison.Ordinal)) ?? []);
        Assert.Equal(0, MetadataEditService.PreviewStrip(path, MetadataStripCategory.Gps).RemovedCount);
    }

    [Fact]
    public void StripMetadata_GpsCategory_RemovesXmpLocationButKeepsRating()
    {
        using var image = CreateImageWithExif();
        image.SetProfile(new XmpProfile(System.Text.Encoding.UTF8.GetBytes(XmpWithLocation)));

        var result = MetadataEditService.StripMetadata(image, MetadataStripCategory.Gps);

        Assert.Contains(result.RemovedTagNames, n => n == "Xmp:GPSLatitude");
        Assert.Contains(result.RemovedTagNames, n => n == "Xmp:GPSLongitude");
        Assert.Contains(result.RemovedTagNames, n => n == "Xmp:City");

        var xmp = image.GetXmpProfile();
        Assert.NotNull(xmp);
        var xml = xmp!.ToXDocument()!.ToString();
        Assert.DoesNotContain("GPSLatitude", xml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GPSLongitude", xml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Seattle", xml, StringComparison.Ordinal);
        Assert.Contains("Rating", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void StripMetadata_GpsCategory_RemovesIptcLocationRecords()
    {
        using var image = CreateImageWithExif();
        var iptc = new IptcProfile();
        iptc.SetValue(IptcTag.City, "Seattle");
        iptc.SetValue(IptcTag.Country, "USA");
        iptc.SetValue(IptcTag.Caption, "Keep me");
        image.SetProfile(iptc);

        var result = MetadataEditService.StripMetadata(image, MetadataStripCategory.Gps);

        Assert.Contains(result.RemovedTagNames, n => n == "Iptc:City");
        Assert.Contains(result.RemovedTagNames, n => n == "Iptc:Country");

        var reloaded = image.GetIptcProfile();
        Assert.NotNull(reloaded);
        Assert.Null(reloaded!.GetValue(IptcTag.City));
        Assert.Null(reloaded.GetValue(IptcTag.Country));
        Assert.NotNull(reloaded.GetValue(IptcTag.Caption));
    }

    [Fact]
    public void StripMetadata_All_RemovesXmpAndIptcProfiles()
    {
        using var image = CreateImageWithExif();
        image.SetProfile(new XmpProfile(System.Text.Encoding.UTF8.GetBytes(XmpWithLocation)));
        var iptc = new IptcProfile();
        iptc.SetValue(IptcTag.City, "Seattle");
        image.SetProfile(iptc);

        var result = MetadataEditService.StripMetadata(image, MetadataStripCategory.All);

        Assert.Contains(result.RemovedTagNames, n => n == "Profile:xmp");
        Assert.Contains(result.RemovedTagNames, n => n == "Profile:iptc");
        Assert.Null(image.GetXmpProfile());
        Assert.Null(image.GetIptcProfile());
    }

    [Theory]
    [InlineData(new ushort[] { 0 }, 0)]
    [InlineData(new ushort[] { 0, 0x1F }, 2)]
    public void StripMetadata_GpsCategory_KnowsWhatIsALocation(ushort[] tags, int expected)
    {
        // 0 is the version of the GPS block, which cameras write even without a fix. 0x1F is the
        // accuracy, a tag the library has no name for.
        var exif = new JpegMetadataSamples.ExifBuilder(littleEndian: true);
        var location = exif.AddDirectory(0, [.. tags.Select(tag => tag == 0
            ? (tag, (ushort)1, new byte[] { 2, 3, 0, 0 })
            : (tag, (ushort)5, [.. exif.Long(5), .. exif.Long(1)]))]);
        using var image = new MagickImage(MagickColors.Blue, 8, 8);
        image.SetProfile(new ExifProfile(exif.Build(exif.AddDirectory(0, (0x8825, 4, exif.Long(location))))));

        Assert.Equal(expected, MetadataEditService.StripMetadata(image, MetadataStripCategory.Gps).RemovedCount);
    }

    private const string XmpWithLocation =
        """
        <x:xmpmeta xmlns:x="adobe:ns:meta/">
          <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
            <rdf:Description rdf:about=""
                xmlns:exif="http://ns.adobe.com/exif/1.0/"
                xmlns:photoshop="http://ns.adobe.com/photoshop/1.0/"
                xmlns:xmp="http://ns.adobe.com/xap/1.0/"
                exif:GPSLatitude="47,36.0N"
                photoshop:City="Seattle">
              <exif:GPSLongitude>122,19.0W</exif:GPSLongitude>
              <xmp:Rating>5</xmp:Rating>
            </rdf:Description>
          </rdf:RDF>
        </x:xmpmeta>
        """;

    private static MagickImage CreateImageWithExif()
    {
        var image = new MagickImage(MagickColors.Blue, 8, 8) { Format = MagickFormat.Jpeg };
        var exif = new ExifProfile();
        exif.SetValue(ImageMagick.ExifTag.Make, "TestCamera");
        exif.SetValue(ImageMagick.ExifTag.Model, "TestModel");
        exif.SetValue(ImageMagick.ExifTag.Software, "TestSoftware");
        exif.SetValue(ImageMagick.ExifTag.GPSLatitude, new Rational[] { new(47, 1), new(36, 1), new(0, 1) });
        exif.SetValue(ImageMagick.ExifTag.GPSLongitude, new Rational[] { new(122, 1), new(19, 1), new(0, 1) });
        exif.SetValue(ImageMagick.ExifTag.DateTime, "2024:01:15 10:30:00");
        image.SetProfile(exif);
        return image;
    }

    private static string WriteImageWithExif(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        using var image = CreateImageWithExif();
        image.Write(path);
        return path;
    }

    [Fact]
    public void StripMetadata_All_LeavesOnlyThePictureAndItsColorProfile()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "posted.jpg");
        using (var image = new MagickImage(MagickColors.Teal, 64, 48))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Artist, "Jane Doe");
            exif.SetValue(ExifTag.Copyright, "Jane Doe 2026");
            exif.SetValue(ExifTag.Make, "Canon");
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            image.SetProfile(exif);
            image.SetProfile(new XmpProfile(System.Text.Encoding.UTF8.GetBytes(XmpWithLocation)));
            var iptc = new IptcProfile();
            iptc.SetValue(IptcTag.Byline, "Jane Doe");
            image.SetProfile(iptc);
            image.SetProfile(ColorProfiles.AppleRGB);
            image.SetAttribute("comment", "shot at home");
            image.Orientation = Orientation.RightTop;
            image.Write(path);
        }

        using (var stored = new MagickImage(path))
            Assert.Equal(Orientation.RightTop, stored.Orientation);

        var preview = MetadataEditService.PreviewStrip(path, MetadataStripCategory.All);
        var result = MetadataEditService.StripMetadata(path, MetadataStripCategory.All);

        Assert.Equal(preview.RemovedTagNames, result.RemovedTagNames);
        Assert.Contains("Artist", result.RemovedTagNames);
        Assert.DoesNotContain("Orientation", result.RemovedTagNames);
        using var reloaded = new MagickImage(path);
        // The picture data isn't touched, so the photo is still turned by its tag, which is all the EXIF data left.
        Assert.Equal(ExifTag.Orientation, Assert.Single(reloaded.GetExifProfile()!.Values).Tag);
        Assert.Equal(Orientation.RightTop, reloaded.Orientation);
        Assert.Null(reloaded.GetXmpProfile());
        Assert.Null(reloaded.GetIptcProfile());
        Assert.False(reloaded.HasProfile("8bim"));
        Assert.Null(reloaded.GetAttribute("comment"));
        Assert.True(reloaded.HasProfile("icc"));
        Assert.Equal((64u, 48u), (reloaded.Width, reloaded.Height));
    }

    // V140-249: removing metadata from a JPEG rewrites only the segments in front of its picture data.
    [Theory]
    [InlineData(MetadataStripCategory.Gps)]
    [InlineData(MetadataStripCategory.All)]
    public void StripMetadata_Jpeg_KeepsThePictureDataByteForByte(MetadataStripCategory category)
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "located.jpg");
        using (var image = CreateImageWithExif())
        {
            var iptc = new IptcProfile();
            iptc.SetValue(IptcTag.City, "Seattle");
            iptc.SetValue(IptcTag.Caption, "Keep me");
            image.SetProfile(iptc);
            image.SetProfile(new XmpProfile(System.Text.Encoding.UTF8.GetBytes(XmpWithLocation)));
            var exif = image.GetExifProfile()!;
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            image.SetProfile(exif);
            image.Orientation = Orientation.RightTop;
            image.Write(path);
        }

        var before = File.ReadAllBytes(path);

        Assert.True(MetadataEditService.StripMetadata(path, category).RemovedCount > 0);

        var after = File.ReadAllBytes(path);
        Assert.Equal(JpegMetadataRewriteTests.PictureData(before), JpegMetadataRewriteTests.PictureData(after));
        Assert.True(after.AsSpan().IndexOf("Seattle"u8) < 0);
        using var reloaded = new MagickImage(path);
        Assert.Equal(Orientation.RightTop, reloaded.Orientation);
        Assert.DoesNotContain(reloaded.GetExifProfile()!.Values, value => value.Tag.ToString().StartsWith("GPS", StringComparison.Ordinal));
        Assert.Equal(category == MetadataStripCategory.Gps ? "Keep me" : null, reloaded.GetIptcProfile()?.GetValue(IptcTag.Caption)?.Value);
        Assert.Equal(0, MetadataEditService.PreviewStrip(path, category).RemovedCount);
    }

    // V140-249: the gain map of an Ultra HDR photo is a second picture behind the first, found through
    // the multi-picture index. Both stay, and the index still points at the gain map.
    [Theory]
    [InlineData(MetadataStripCategory.Gps)]
    [InlineData(MetadataStripCategory.All)]
    public void StripMetadata_UltraHdrJpeg_KeepsItsIndexAndGainMap(MetadataStripCategory category)
    {
        using var temp = TestDirectory.Create();
        var plain = UltraHdrFixture.Jpeg(MagickColors.White, 8, 4);
        byte[] description =
        [
            .. "http://ns.adobe.com/xap/1.0/\0"u8,
            .. JpegMetadataSamples.Xmp("xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\" hdrgm:Version=\"1.0\" hdrgm:GainMapMax=\"2.0\"")
        ];
        byte[] gainMap = [.. plain[..2], 0xFF, 0xE1, (byte)((description.Length + 2) >> 8), (byte)(description.Length + 2), .. description, .. plain[2..]];

        // The EXIF data sits in front of the index, so removing the location moves the index and the gain map.
        var exif = MetadataLocationTests.ExifWithLocation(littleEndian: true);
        var first = JpegMetadataRewriteTests.Jpeg((0xE1, exif), (0xE2, JpegMetadataRewriteTests.MultiPictureIndex(0, 0, 0)));
        var tiff = 20 + 4 + exif.Length + 4 + 4;
        first = JpegMetadataRewriteTests.Jpeg((0xE1, exif), (0xE2, JpegMetadataRewriteTests.MultiPictureIndex((uint)first.Length, (uint)(first.Length - tiff), (uint)gainMap.Length)));
        var path = Path.Combine(temp.Path, "hdr.jpg");
        File.WriteAllBytes(path, [.. first, .. gainMap]);
        Assert.Equal((first.Length, gainMap.Length), GainMapInspectionService.FindSecondaryJpeg(File.ReadAllBytes(path)));

        Assert.True(MetadataEditService.StripMetadata(path, category).RemovedCount > 0);

        var after = File.ReadAllBytes(path);
        var (start, length) = Assert.NotNull(GainMapInspectionService.FindSecondaryJpeg(after));
        Assert.Equal(gainMap, after[start..(start + length)]);
        Assert.Equal(start + length, after.Length);
        Assert.Equal(JpegMetadataRewriteTests.PictureData(first), JpegMetadataRewriteTests.PictureData(after)[..^gainMap.Length]);
        Assert.True(GainMapInspectionService.Inspect(after).HasMultiPictureImage);
        using var reloaded = new MagickImage(after);
        Assert.DoesNotContain(reloaded.GetExifProfile()?.Values ?? [], value => value.Tag.ToString().StartsWith("GPS", StringComparison.Ordinal));
    }

    // V140-296: "All" keeps the main picture's hdrgm fields and the directory naming its gain map,
    // which some readers check before they look for the gain map, and nothing else of that XMP.
    [Fact]
    public void StripMetadata_All_UltraHdrJpeg_KeepsOnlyTheGainMapFieldsInTheMainXmp()
    {
        static byte[] Segment(byte marker, byte[] payload) => [0xFF, marker, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2), .. payload];
        XNamespace hdrgm = "http://ns.adobe.com/hdr-gain-map/1.0/";
        XNamespace container = "http://ns.google.com/photos/1.0/container/";
        XNamespace item = "http://ns.google.com/photos/1.0/container/item/";

        using var temp = TestDirectory.Create();
        var plain = UltraHdrFixture.Jpeg(MagickColors.White, 8, 4);
        byte[] description =
        [
            .. "http://ns.adobe.com/xap/1.0/\0"u8,
            .. JpegMetadataSamples.Xmp("xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\" hdrgm:Version=\"1.0\" hdrgm:GainMapMax=\"2.0\"")
        ];
        // The gain map's own EXIF goes too, so the directory has to learn its new length.
        byte[] gainMap = [.. plain[..2], .. Segment(0xE1, MetadataLocationTests.ExifWithLocation(littleEndian: true)), .. Segment(0xE1, description), .. plain[2..]];
        byte[] mainXmp =
        [
            .. "http://ns.adobe.com/xap/1.0/\0"u8,
            .. JpegMetadataSamples.Xmp(
                "xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" " +
                "xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" " +
                "xmlns:exif=\"http://ns.adobe.com/exif/1.0/\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" " +
                "hdrgm:Version=\"1.0\" exif:GPSLatitude=\"47,36.6N\" GCamera:MotionPhoto=\"1\"",
                "<dc:creator><rdf:Seq><rdf:li>Jane Doe</rdf:li></rdf:Seq></dc:creator><Container:Directory><rdf:Seq>" +
                "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\"/></rdf:li>" +
                $"<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"GainMap\" Item:Mime=\"image/jpeg\" Item:Length=\"{gainMap.Length}\"/></rdf:li>" +
                "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"MotionPhoto\" Item:Mime=\"video/mp4\" Item:Length=\"1000\"/></rdf:li>" +
                "</rdf:Seq></Container:Directory>")
        ];
        var first = JpegMetadataRewriteTests.Jpeg((0xE1, mainXmp), (0xE2, JpegMetadataRewriteTests.MultiPictureIndex(0, 0, 0)));
        var tiff = 20 + 4 + mainXmp.Length + 4 + 4;
        first = JpegMetadataRewriteTests.Jpeg((0xE1, mainXmp), (0xE2, JpegMetadataRewriteTests.MultiPictureIndex((uint)first.Length, (uint)(first.Length - tiff), (uint)gainMap.Length)));
        var path = Path.Combine(temp.Path, "hdr.jpg");
        File.WriteAllBytes(path, [.. first, .. gainMap]);

        var result = MetadataEditService.StripMetadata(path, MetadataStripCategory.All);

        Assert.Contains("Profile:xmp", result.RemovedTagNames);
        var after = File.ReadAllBytes(path);
        var (start, length) = Assert.NotNull(GainMapInspectionService.FindSecondaryJpeg(after));
        Assert.True(length < gainMap.Length);
        var kept = Assert.Single(JpegMetadataRewriteTests.MainXmp(after).Descendants(XName.Get("Description", "http://www.w3.org/1999/02/22-rdf-syntax-ns#")));
        Assert.Equal("1.0", (string?)kept.Attribute(hdrgm + "Version"));
        Assert.Equal([hdrgm + "Version"], kept.Attributes().Where(a => !a.IsNamespaceDeclaration && a.Name.LocalName != "about").Select(a => a.Name));
        Assert.Equal([container + "Directory"], kept.Elements().Select(e => e.Name));
        var items = kept.Descendants(container + "Item").ToList();
        Assert.Equal(["Primary", "GainMap"], items.Select(i => (string?)i.Attribute(item + "Semantic")));
        Assert.Equal(length.ToString(System.Globalization.CultureInfo.InvariantCulture), (string?)items[1].Attribute(item + "Length"));
        // Readers that match the prefix, like this app's own inspection, still find the version.
        var inspection = GainMapInspectionService.Inspect(path);
        Assert.True(inspection is { Present: true, Version: "1.0", HasMultiPictureImage: true });
        Assert.NotNull(GainMapInspectionService.ExtractGainMap(path));
        Assert.True(after.AsSpan(start, length).IndexOf("hdrgm:GainMapMax=\"2.0\""u8) >= 0);
        Assert.Equal(0, MetadataEditService.PreviewStrip(path, MetadataStripCategory.All).RemovedCount);
    }
}
