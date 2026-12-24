using System.Globalization;
using System.IO;
using ImageMagick;
using Images.Localization;
using Images.Services;

namespace Images.Tests;

/// <summary>The coordinates row: its text, what it copies and the map link it opens.</summary>
[Collection("LocalizationCulture")]
public sealed class PhotoLocationTests
{
    [Theory]
    [InlineData(45.5, -122.6, "https://www.openstreetmap.org/?mlat=45.5&mlon=-122.6#map=15/45.5/-122.6")]
    [InlineData(-33.856784, 151.215297, "https://www.openstreetmap.org/?mlat=-33.856784&mlon=151.215297#map=15/-33.856784/151.215297")]
    [InlineData(-0.0000004, -179.9999996, "https://www.openstreetmap.org/?mlat=0&mlon=-180#map=15/0/-180")]
    [InlineData(90, 180, "https://www.openstreetmap.org/?mlat=90&mlon=180#map=15/90/180")]
    public void MapUrl_UsesADecimalPointInACommaCulture(double latitude, double longitude, string url)
    {
        InCulture("de-DE", () =>
        {
            var location = PhotoLocation.TryCreate(latitude, longitude)!;

            Assert.Equal(url, location.MapUrl);
            Assert.True(Uri.TryCreate(location.MapUrl, UriKind.Absolute, out var uri));
            Assert.Equal("www.openstreetmap.org", uri!.Host);
        });
    }

    [Fact]
    public void ShownAndCopiedText_FollowTheCultureAndThePointRespectively()
    {
        InCulture("de-DE", () =>
        {
            var location = PhotoLocation.TryCreate(45.5, -122.6)!;

            Assert.Equal("45,500000, -122,600000", location.Display);
            Assert.Equal("45.5, -122.6", location.CopyText);
            Assert.True(MetadataFields.IsValid(MetadataField.Location, location.CopyText));
        });
    }

    [Theory]
    [InlineData(double.NaN, 0)]
    [InlineData(0, double.NaN)]
    [InlineData(double.PositiveInfinity, 0)]
    [InlineData(0, double.NegativeInfinity)]
    [InlineData(90.5, 0)]
    [InlineData(0, -180.5)]
    public void TryCreate_GivesNoPlaceForACoordinateThatIsNotOne(double latitude, double longitude)
    {
        Assert.Null(PhotoLocation.TryCreate(latitude, longitude));
        Assert.Null(PhotoLocation.TryCreate(null, longitude));
        Assert.Null(PhotoLocation.TryCreate(latitude, null));
    }

    [Fact]
    public void Read_GivesTheCoordinatesRowItsPlace_AndNoOtherRow()
    {
        using var temp = TestDirectory.Create();
        var path = WriteJpeg(temp.Path, [new(27, 1), new(5, 1), new(59, 1)], "N", [new(82, 1), new(27, 1), new(15, 1)], "W");

        var rows = ImageMetadataService.Read(path).Rows;

        var coordinates = Assert.Single(rows, row => row.HasLocation);
        Assert.Equal(Strings.MetadataGps, coordinates.Label);
        Assert.Equal(coordinates.Location!.Display, coordinates.Value);
        Assert.InRange(Math.Abs(coordinates.Location.Latitude - 27.099722), 0, 1e-6);
        Assert.InRange(Math.Abs(coordinates.Location.Longitude + 82.454167), 0, 1e-6);
        Assert.Contains(rows, row => row.Label == Strings.MetadataPlace && !row.HasLocation);
    }

    [Theory]
    [InlineData(0u, 0u)]
    [InlineData(1u, 0u)]
    [InlineData(95u, 1u)]
    public void Read_MalformedCoordinate_GivesNoRowAndNoLink(uint degrees, uint denominator)
    {
        using var temp = TestDirectory.Create();
        var path = WriteJpeg(temp.Path, [new(degrees, denominator), new(0, 1), new(0, 1)], "N", [new(10, 1), new(0, 1), new(0, 1)], "E");

        var rows = ImageMetadataService.Read(path).Rows;

        Assert.DoesNotContain(rows, row => row.HasLocation || row.Label == Strings.MetadataGps || row.Label == Strings.MetadataPlace);
    }

    private static string WriteJpeg(string folder, Rational[] latitude, string latitudeReference, Rational[] longitude, string longitudeReference)
    {
        var path = Path.Combine(folder, "photo.jpg");
        using var image = new MagickImage(MagickColors.SteelBlue, 16, 16) { Format = MagickFormat.Jpeg };
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.GPSLatitude, latitude);
        exif.SetValue(ExifTag.GPSLatitudeRef, latitudeReference);
        exif.SetValue(ExifTag.GPSLongitude, longitude);
        exif.SetValue(ExifTag.GPSLongitudeRef, longitudeReference);
        image.SetProfile(exif);
        image.Write(path);
        return path;
    }

    private static void InCulture(string name, Action action)
    {
        var (culture, uiCulture) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
            action();
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (culture, uiCulture);
        }
    }
}
