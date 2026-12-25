using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class ShareSheetServiceTests
{
    [Fact]
    public void Prepare_SharesAGeotaggedPhotoAsACopyWithoutItsLocation_UnderItsOwnName_AndPrunesOldCopies()
    {
        using var temp = TestDirectory.Create();
        var copies = Path.Combine(temp.Path, "share");
        var stale = Directory.CreateDirectory(Path.Combine(copies, "old"));
        Directory.SetCreationTimeUtc(stale.FullName, DateTime.UtcNow.AddDays(-8));
        var geotagged = Path.Combine(temp.Path, "venice.jpg");
        using (var image = new MagickImage(MagickColors.SlateGray, 32, 24))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.GPSLatitudeRef, "N");
            exif.SetValue(ExifTag.GPSLatitude, [new Rational(27, 1), new Rational(6, 1), new Rational(0, 1)]);
            exif.SetValue(ExifTag.GPSLongitudeRef, "W");
            exif.SetValue(ExifTag.GPSLongitude, [new Rational(82, 1), new Rational(27, 1), new Rational(0, 1)]);
            image.SetProfile(exif);
            image.Write(geotagged, MagickFormat.Jpeg);
        }
        var plain = Path.Combine(temp.Path, "plain.png");
        using (var image = new MagickImage(MagickColors.SlateGray, 32, 24))
            image.Write(plain, MagickFormat.Png);

        var prepared = ShareSheetService.Prepare([geotagged, plain], copies, DateTimeOffset.UtcNow);

        Assert.True(prepared.LocationLeftOut);
        var copy = prepared.Files[0];
        Assert.Equal("venice.jpg", Path.GetFileName(copy));
        Assert.StartsWith(copies, copy, StringComparison.OrdinalIgnoreCase);
        Assert.False(GpxMatchService.ReadFacts(copy).HasLocation);
        Assert.True(GpxMatchService.ReadFacts(geotagged).HasLocation);
        Assert.Equal(plain, prepared.Files[1]);
        Assert.False(Directory.Exists(stale.FullName));
        // The WinRT projection loads and Windows 11 reports the share sheet, so the Share entry shows.
        Assert.True(ShareSheetService.IsAvailable);
    }
}
