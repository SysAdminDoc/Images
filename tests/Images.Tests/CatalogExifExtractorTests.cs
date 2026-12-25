using System.IO;
using Images.Services;
using ImageMagick;

namespace Images.Tests;

public sealed class CatalogExifExtractorTests
{
    [Fact]
    public void Extract_NullProfile_ReturnsEmpty()
    {
        var facts = CatalogExifExtractor.Extract((IExifProfile?)null);

        Assert.Same(CatalogExifFacts.Empty, CatalogExifFacts.Empty);
        Assert.True(facts.IsEmpty);
        Assert.False(facts.HasGeo);
    }

    // V140-154: scans and exports often carry only the digitized date. The library, the Details
    // pane, rename patterns and GPX matching all fall back to it, and the original still wins.
    [Fact]
    public void ADigitizedDateOnly_IsTheCaptureDateEverywhere_AndTheOriginalWinsWhenPresent()
    {
        using var temp = TestDirectory.Create();
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.DateTimeDigitized, "2024:01:31 10:15:00");
        exif.SetValue(ExifTag.OffsetTimeDigitized, "-05:00");
        var path = Path.Combine(temp.Path, "scan.jpg");
        using (var image = new MagickImage(MagickColors.Gray, 8, 8) { Format = MagickFormat.Jpeg })
        {
            image.SetProfile(exif);
            image.Write(path);
        }
        var expected = new DateTimeOffset(2024, 1, 31, 15, 15, 0, TimeSpan.Zero);

        Assert.Equal(expected, CatalogExifExtractor.Extract(exif).CapturedUtc);
        Assert.Contains(ImageMetadataService.Read(path).Rows, row => row.Label == "Captured");
        Assert.Equal(expected, GpxMatchService.ReadFacts(path).Captured);
        Assert.Equal(new DateTime(2024, 1, 31, 10, 15, 0), RenamePattern.ReadFacts(path).Captured);

        exif.SetValue(ExifTag.DateTimeOriginal, "2023:12:25 08:00:00");
        exif.SetValue(ExifTag.OffsetTimeOriginal, "-05:00");
        Assert.Equal(new DateTimeOffset(2023, 12, 25, 13, 0, 0, TimeSpan.Zero), CatalogExifExtractor.Extract(exif).CapturedUtc);
    }

    // V140-157: the standard ISO field tops out at 65535. Above that the real value sits in a
    // 32-bit field, and an ordinary file still reads the standard one.
    [Theory]
    [InlineData(65535, 102400u, 0u, 102400)]
    [InlineData(65535, 0u, 204800u, 204800)]
    [InlineData(400, 102400u, 0u, 400)]
    [InlineData(65535, 0u, 0u, 65535)]
    public void Extract_ReadsTheRealIsoWhenTheStandardFieldIsFull(int ratings, uint isoSpeed, uint exposureIndex, int expected)
    {
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.ISOSpeedRatings, [(ushort)ratings]);
        if (isoSpeed > 0)
            exif.SetValue(ExifTag.ISOSpeed, isoSpeed);
        if (exposureIndex > 0)
            exif.SetValue(ExifTag.RecommendedExposureIndex, exposureIndex);

        Assert.Equal(expected, CatalogExifExtractor.Extract(exif).Iso);
    }

    [Fact]
    public void Extract_NorthEastGps_ProducesPositiveDecimalDegrees()
    {
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.GPSLatitude, Dms(37, 48, 30));   // 37°48'30"
        exif.SetValue(ExifTag.GPSLatitudeRef, "N");
        exif.SetValue(ExifTag.GPSLongitude, Dms(122, 25, 0));  // 122°25'00"
        exif.SetValue(ExifTag.GPSLongitudeRef, "E");

        var facts = CatalogExifExtractor.Extract(exif);

        Assert.True(facts.HasGeo);
        Assert.Equal(37.8083, facts.Latitude!.Value, 3);
        Assert.Equal(122.4167, facts.Longitude!.Value, 3);
    }

    [Fact]
    public void Extract_SouthWestGps_NegatesDecimalDegrees()
    {
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.GPSLatitude, Dms(33, 51, 54));
        exif.SetValue(ExifTag.GPSLatitudeRef, "S");
        exif.SetValue(ExifTag.GPSLongitude, Dms(70, 39, 0));
        exif.SetValue(ExifTag.GPSLongitudeRef, "W");

        var facts = CatalogExifExtractor.Extract(exif);

        Assert.True(facts.Latitude < 0);
        Assert.True(facts.Longitude < 0);
        Assert.Equal(-33.865, facts.Latitude!.Value, 3);
        Assert.Equal(-70.65, facts.Longitude!.Value, 3);
    }

    [Fact]
    public void Extract_LoneLatitudeWithoutLongitude_DropsGeo()
    {
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.GPSLatitude, Dms(10, 0, 0));
        exif.SetValue(ExifTag.GPSLatitudeRef, "N");

        var facts = CatalogExifExtractor.Extract(exif);

        Assert.Null(facts.Latitude);
        Assert.Null(facts.Longitude);
        Assert.False(facts.HasGeo);
    }

    [Fact]
    public void Extract_OutOfRangeLatitude_DropsGeo()
    {
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.GPSLatitude, Dms(200, 0, 0));   // impossible
        exif.SetValue(ExifTag.GPSLatitudeRef, "N");
        exif.SetValue(ExifTag.GPSLongitude, Dms(10, 0, 0));
        exif.SetValue(ExifTag.GPSLongitudeRef, "E");

        var facts = CatalogExifExtractor.Extract(exif);

        Assert.False(facts.HasGeo);
    }

    [Fact]
    public void Extract_CameraAndExposureFields_Populate()
    {
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Make, "Canon");
        exif.SetValue(ExifTag.Model, "EOS R5");
        exif.SetValue(ExifTag.LensModel, "RF24-70mm F2.8 L IS USM");
        exif.SetValue(ExifTag.ISOSpeedRatings, new ushort[] { 400 });
        exif.SetValue(ExifTag.FocalLength, new Rational(50, 1));
        exif.SetValue(ExifTag.FNumber, new Rational(28, 10));
        exif.SetValue(ExifTag.ExposureTime, new Rational(1, 250));

        var facts = CatalogExifExtractor.Extract(exif);

        Assert.Equal("Canon", facts.CameraMake);
        Assert.Equal("EOS R5", facts.CameraModel);
        Assert.Equal("RF24-70mm F2.8 L IS USM", facts.LensModel);
        Assert.Equal(400, facts.Iso);
        Assert.Equal(50, facts.FocalLengthMm!.Value, 3);
        Assert.Equal(2.8, facts.FNumber!.Value, 3);
        Assert.Equal(1.0 / 250.0, facts.ExposureSeconds!.Value, 6);
    }

    [Fact]
    public void Extract_CapturedTimeWithExplicitOffset_IsDeterministicUtc()
    {
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.DateTimeOriginal, "2021:07:15 14:30:00");
        exif.SetValue(ExifTag.OffsetTimeOriginal, "+00:00");

        var facts = CatalogExifExtractor.Extract(exif);

        Assert.NotNull(facts.CapturedUtc);
        Assert.Equal(new DateTimeOffset(2021, 7, 15, 14, 30, 0, TimeSpan.Zero), facts.CapturedUtc!.Value);
    }

    [Fact]
    public void Extract_ZeroExposure_IsRejected()
    {
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.FNumber, new Rational(0, 1));

        var facts = CatalogExifExtractor.Extract(exif);

        Assert.Null(facts.FNumber);
    }

    // V140-153: some phones store GPS degrees as signed rationals (EXIF type 10) where the standard
    // says unsigned (type 5). The same place written both ways reads the same in the catalog, the
    // Details pane, the metadata editor and GPX matching, and removing the location removes it.
    [Fact]
    public void GpsStoredAsSignedRationals_ReadsLikeItsUnsignedTwin_AndCanBeRemoved()
    {
        using var temp = TestDirectory.Create();
        var unsigned = WriteGpsJpeg(temp.Path, "unsigned.jpg", ExifValue.RationalType, [33, 51, 54], "S");
        var signed = WriteGpsJpeg(temp.Path, "signed.jpg", ExifValue.SignedRationalType, [-33, 51, 54], "N");

        var expected = CatalogLocation(unsigned);
        Assert.Equal(-33.865, expected.Latitude!.Value, 3);
        Assert.Equal(151.21, expected.Longitude!.Value, 3);
        Assert.Equal(expected, CatalogLocation(signed));

        var shown = ImageMetadataService.Read(unsigned).Rows.Single(row => row.HasLocation).Location;
        Assert.Equal(shown, ImageMetadataService.Read(signed).Rows.Single(row => row.HasLocation).Location);
        Assert.Equal(MetadataWriteService.Read(unsigned)[MetadataField.Location], MetadataWriteService.Read(signed)[MetadataField.Location]);
        Assert.True(GpxMatchService.ReadFacts(signed).HasLocation);

        Assert.True(MetadataEditService.StripGpsMetadata(signed) > 0);
        Assert.Equal((null, null), CatalogLocation(signed));
        Assert.False(GpxMatchService.ReadFacts(signed).HasLocation);
    }

    private static (double? Latitude, double? Longitude) CatalogLocation(string path)
    {
        using var image = new MagickImage(path);
        var facts = CatalogExifExtractor.Extract(image);
        return (facts.Latitude, facts.Longitude);
    }

    // A JPEG whose latitude and longitude are written as the given EXIF type.
    private static string WriteGpsJpeg(string folder, string name, ushort type, int[] latitude, string latitudeReference)
    {
        static ExifValue Degrees(ushort type, int[] parts)
        {
            var data = new byte[parts.Length * 8];
            for (var i = 0; i < parts.Length; i++)
            {
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(i * 8), parts[i]);
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(i * 8 + 4), 1);
            }

            return new ExifValue(type, (uint)parts.Length, data);
        }

        var exif = ExifDirectoryEditor.Apply(null,
        [
            (ExifDirectory.Location, (ushort)0x0000, ExifValue.Bytes(2, 3, 0, 0)),
            (ExifDirectory.Location, (ushort)0x0001, ExifValue.Text(latitudeReference)),
            (ExifDirectory.Location, (ushort)0x0002, Degrees(type, latitude)),
            (ExifDirectory.Location, (ushort)0x0003, ExifValue.Text("E")),
            (ExifDirectory.Location, (ushort)0x0004, Degrees(type, [151, 12, 36])),
        ]);
        var path = Path.Combine(folder, name);
        using var image = new MagickImage(MagickColors.SlateGray, 32, 24);
        image.SetProfile(new ExifProfile(exif!));
        image.Write(path);
        return path;
    }

    private static Rational[] Dms(uint degrees, uint minutes, uint seconds)
        => [new Rational(degrees, 1), new Rational(minutes, 1), new Rational(seconds, 1)];
}
