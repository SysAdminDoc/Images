using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class AssetSmartFilterServiceTests
{
    [Fact]
    public void Filter_MatchesFormatOrientationDimensionsDatePaletteAndDuplicateStatus()
    {
        using var temp = TestDirectory.Create();
        var now = new DateTimeOffset(2026, 5, 5, 12, 0, 0, TimeSpan.Zero);
        var landscape = WriteImage(temp.Path, "landscape.png", MagickColors.Red, 4200, 3000, now.AddDays(-2));
        var duplicate = Path.Combine(temp.Path, "landscape-copy.png");
        File.Copy(landscape, duplicate);
        File.SetLastWriteTimeUtc(duplicate, now.AddDays(-2).UtcDateTime);
        var portrait = WriteImage(temp.Path, "portrait.jpg", MagickColors.Blue, 900, 1800, now.AddDays(-20));

        var result = AssetSmartFilterService.Filter(
            AssetSmartFilterService.BuildIndex([landscape, duplicate, portrait], now),
            "format:png orientation:landscape size:large date:week palette:red duplicate:yes");

        Assert.Equal(
            new[] { landscape, duplicate }.OrderBy(path => path, StringComparer.OrdinalIgnoreCase),
            result.Items.Select(item => item.Path).OrderBy(path => path, StringComparer.OrdinalIgnoreCase));
        Assert.True(result.HasStructuredFilters);
        Assert.Contains("format:png", result.Summary);
        Assert.Contains("duplicates", result.Summary);
    }

    [Fact]
    public void Filter_ReadsRatingAndKeywordSidecars()
    {
        using var temp = TestDirectory.Create();
        var now = new DateTimeOffset(2026, 5, 5, 12, 0, 0, TimeSpan.Zero);
        var portrait = WriteImage(temp.Path, "portrait.png", MagickColors.Blue, 900, 1800, now.AddDays(-20));
        var landscape = WriteImage(temp.Path, "landscape.png", MagickColors.Green, 1800, 900, now.AddDays(-20));
        File.WriteAllText(
            portrait + ".xmp",
            """
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#"
                       xmlns:xmp="http://ns.adobe.com/xap/1.0/"
                       xmlns:dc="http://purl.org/dc/elements/1.1/">
                <rdf:Description xmp:Rating="5">
                  <dc:subject>
                    <rdf:Bag>
                      <rdf:li>Portrait</rdf:li>
                      <rdf:li>Client Select</rdf:li>
                    </rdf:Bag>
                  </dc:subject>
                </rdf:Description>
              </rdf:RDF>
            </x:xmpmeta>
            """);

        var result = AssetSmartFilterService.Filter(
            AssetSmartFilterService.BuildIndex([portrait, landscape], now),
            "rating:>=4 tag:portrait palette:blue orientation:portrait date:month");

        var item = Assert.Single(result.Items);
        Assert.Equal(portrait, item.Path);
        Assert.Equal(5, item.Rating);
        Assert.Contains("Portrait", item.Tags);
    }

    [Fact]
    public void Filter_SupportsFolderTextUniqueAndUnratedQueries()
    {
        using var temp = TestDirectory.Create();
        var now = new DateTimeOffset(2026, 5, 5, 12, 0, 0, TimeSpan.Zero);
        var unique = WriteImage(temp.Path, "unique.png", MagickColors.Gray, 32, 32, now.AddDays(-400));
        var duplicateA = WriteImage(temp.Path, "dupe-a.png", MagickColors.Yellow, 32, 32, now);
        var duplicateB = Path.Combine(temp.Path, "dupe-b.png");
        File.Copy(duplicateA, duplicateB);
        File.SetLastWriteTimeUtc(duplicateB, now.UtcDateTime);

        var result = AssetSmartFilterService.Filter(
            AssetSmartFilterService.BuildIndex([unique, duplicateA, duplicateB], now),
            $"folder:{Path.GetFileName(temp.Path)} duplicate:no rating:unrated date:older gray");

        var item = Assert.Single(result.Items);
        Assert.Equal(unique, item.Path);
        Assert.Equal("unique", item.DuplicateStatus);
        Assert.Equal("gray", item.Palette);
    }

    [Fact]
    public void Filter_FindsPhotosMissingKeywordsAPlaceOrACaptureDate_InTheSearchAndAsCollectionRules()
    {
        using var temp = TestDirectory.Create();
        var now = new DateTimeOffset(2026, 5, 5, 12, 0, 0, TimeSpan.Zero);
        var full = Path.Combine(temp.Path, "full.jpg");
        using (var image = new MagickImage(MagickColors.Teal, 64, 48) { Format = MagickFormat.Jpeg })
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.DateTimeOriginal, "2019:07:04 10:30:00");
            exif.SetValue(ExifTag.GPSLatitude, [new Rational(27, 1), new Rational(5, 1), new Rational(0, 1)]);
            exif.SetValue(ExifTag.GPSLatitudeRef, "N");
            exif.SetValue(ExifTag.GPSLongitude, [new Rational(82, 1), new Rational(26, 1), new Rational(0, 1)]);
            exif.SetValue(ExifTag.GPSLongitudeRef, "W");
            image.SetProfile(exif);
            image.Write(full);
        }
        File.WriteAllText(
            full + ".xmp",
            """
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:dc="http://purl.org/dc/elements/1.1/">
                <rdf:Description><dc:subject><rdf:Bag><rdf:li>Beach</rdf:li></rdf:Bag></dc:subject></rdf:Description>
              </rdf:RDF>
            </x:xmpmeta>
            """);
        var bare = Path.Combine(temp.Path, "bare.jpg");
        using (var image = new MagickImage(MagickColors.Teal, 64, 48) { Format = MagickFormat.Jpeg })
            image.Write(bare);

        var index = AssetSmartFilterService.BuildIndex([full, bare], now);

        foreach (var query in new[] { "tag:none", "location:none", "date:none" })
        {
            var result = AssetSmartFilterService.Filter(index, query);
            Assert.Equal(bare, Assert.Single(result.Items).Path);
            Assert.Contains(query, result.ActiveFilters);
        }
        Assert.Equal(full, Assert.Single(AssetSmartFilterService.Filter(index, "location:any").Items).Path);

        foreach (var criteria in new[]
                 {
                     new SmartCollectionCriteria(NoTags: true),
                     new SmartCollectionCriteria(NoLocation: true),
                     new SmartCollectionCriteria(NoCaptureDate: true)
                 })
        {
            Assert.False(criteria.IsEmpty);
            Assert.Equal([bare], index.Where(criteria.Matches).Select(item => item.Path));
        }

        // A file whose metadata wasn't read is unknown, not missing.
        var unread = index.Single(item => item.Path == bare) with { MetadataRead = false };
        Assert.False(new SmartCollectionCriteria(NoCaptureDate: true).Matches(unread));
        Assert.False(new SmartCollectionCriteria(NoLocation: true).Matches(unread));
    }

    // V140-383: taken: reads the capture date on the camera's clock, never the file's modified time.
    [Fact]
    public void Filter_FindsPhotosByTheDayTheyWereTaken_OnTheCamerasClock()
    {
        using var temp = TestDirectory.Create();
        var now = new DateTimeOffset(2026, 5, 5, 12, 0, 0, TimeSpan.Zero);
        var lateNight = WriteTakenJpeg(temp.Path, "late.jpg", "2019:06:14 23:00:00", "-04:00");
        var leapDay = WriteTakenJpeg(temp.Path, "leap.jpg", "2020:02:29 08:15:00", offset: null);
        var modifiedOnly = WriteImage(temp.Path, "modified.png", MagickColors.Red, 64, 48, new DateTimeOffset(2019, 6, 14, 12, 0, 0, TimeSpan.Zero));
        var index = AssetSmartFilterService.BuildIndex([lateNight, leapDay, modifiedOnly], now);

        string[] Found(string query) => AssetSmartFilterService.Filter(index, query).Items
            .Select(item => item.Path)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.Equal(new[] { lateNight }, Found("taken:2019-06-14"));
        Assert.Equal(new[] { lateNight }, Found("taken:2019-06"));
        Assert.Equal(new[] { lateNight }, Found("taken:2019"));
        Assert.Empty(Found("taken:2019-06-15"));
        Assert.Equal(new[] { lateNight, leapDay }, Found("taken:2019..2020"));
        Assert.Equal(new[] { leapDay }, Found("taken:2020-02-29"));
        Assert.Equal(new[] { modifiedOnly }, Found("taken:none"));
        Assert.Contains("taken:2019-06", AssetSmartFilterService.Filter(index, "taken:2019-06").ActiveFilters);
        Assert.False(AssetSmartFilterService.TryParseTaken("2021..2019", out _, out _));
        Assert.False(AssetSmartFilterService.TryParseTaken("2019-6", out _, out _));
    }

    [Theory]
    [InlineData("2019-07-04", "2026-07-04", true)]
    [InlineData("2026-07-04", "2026-07-04", false)]
    [InlineData("2019-07-05", "2026-07-04", false)]
    [InlineData("2019-08-04", "2026-07-04", false)]
    [InlineData("2020-02-29", "2027-02-28", true)]
    [InlineData("2020-02-29", "2028-02-28", false)]
    [InlineData("2020-02-29", "2028-02-29", true)]
    public void OnThisDay_IsTodaysMonthAndDayInAnEarlierYear(string taken, string today, bool expected)
    {
        var capturedLocal = DateTime.Parse(taken, System.Globalization.CultureInfo.InvariantCulture).AddHours(15);
        var captured = new DateTimeOffset(capturedLocal, TimeZoneInfo.Local.GetUtcOffset(capturedLocal)).ToUniversalTime();

        Assert.Equal(expected, SmartCollectionCriteria.IsOnThisDay(captured, DateTime.Parse(today, System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void OnThisDay_IsABuiltInCollection_ListedLatestYearFirst()
    {
        using var temp = TestDirectory.Create();
        var today = DateTime.Today;
        string Photo(string name, DateTime taken)
        {
            var path = Path.Combine(temp.Path, name);
            using var image = new MagickImage(MagickColors.Teal, 16, 16) { Format = MagickFormat.Jpeg };
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.DateTimeOriginal, taken.ToString("yyyy:MM:dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
            image.SetProfile(exif);
            image.Write(path);
            return path;
        }

        // Feb 29 has no "earlier year on the same day" check here; skip the day that can't be built.
        var tenYearsAgo = today.AddYears(-10);
        var twoYearsAgo = today.AddYears(-2);
        if (tenYearsAgo.Day != today.Day || twoYearsAgo.Day != today.Day)
            return;
        var old = Photo("old.jpg", tenYearsAgo.AddHours(9));
        var recent = Photo("recent.jpg", twoYearsAgo.AddHours(9));
        Photo("other-day.jpg", twoYearsAgo.AddDays(-3).AddHours(9));
        Photo("this-year.jpg", today);

        var service = new SmartCollectionService(Path.Combine(temp.Path, "collections.json"));
        var onThisDay = Assert.Single(service.BuiltInCollections, collection => collection.Criteria.OnThisDay == true);
        var matches = service.Find(onThisDay.Name, [temp.Path]);

        Assert.Equal([recent, old], matches.Paths);
    }

    private static string WriteImage(
        string folder,
        string fileName,
        IMagickColor<float> color,
        uint width,
        uint height,
        DateTimeOffset modified)
    {
        var path = Path.Combine(folder, fileName);
        using var image = new MagickImage(color, width, height)
        {
            Format = MagickFormat.Png
        };
        image.Write(path);
        File.SetLastWriteTimeUtc(path, modified.UtcDateTime);
        return path;
    }

    internal static string WriteTakenJpeg(string folder, string fileName, string taken, string? offset)
    {
        var path = Path.Combine(folder, fileName);
        using var image = new MagickImage(MagickColors.Teal, 64, 48) { Format = MagickFormat.Jpeg };
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.DateTimeOriginal, taken);
        if (offset is not null)
            exif.SetValue(ExifTag.OffsetTimeOriginal, offset);
        image.SetProfile(exif);
        image.Write(path);
        return path;
    }
}
