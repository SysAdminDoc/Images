using System.IO;
using System.Xml.Linq;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class CaptureTimeShiftTests
{
    [Fact]
    public void Shift_FortyPhotosByAnHour_MovesTakenAndDigitizedDates_SkipsUndated_AndOneUndoRestoresAll()
    {
        using var temp = TestDirectory.Create();
        var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var dated = Enumerable.Range(0, 39)
            .Select(i => WriteJpeg(Path.Combine(photos, $"cam-{i:00}.jpg"), new DateTime(2024, 5, 1, 10, i, 0)))
            .ToList();
        var png = Path.Combine(photos, "scan.png");
        WriteImage(png, new DateTime(2024, 5, 1, 23, 30, 0), MagickFormat.Png);
        File.WriteAllText(png + ".xmp", """
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
            <rdf:Description rdf:about="" xmlns:xmp="http://ns.adobe.com/xap/1.0/" xmp:CreateDate="2024-05-01T23:30:00" />
            </rdf:RDF></x:xmpmeta>
            """);
        var undated = WriteJpeg(Path.Combine(photos, "undated.jpg"), null);
        List<string> all = [.. dated, png, undated];
        var before = all.ToDictionary(path => path, File.ReadAllBytes);
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var writer = new MetadataWriteService(recovery, JpegMetadataRewriteTests.Backup(temp.Path));

        Assert.True(CaptureTimeShift.TryParse("+1:00", out var shift));
        var rows = CaptureTimeShift.Plan(all, shift, CaptureTimeShift.ReadCaptureDate, today: new DateTime(2026, 12, 25));

        Assert.Equal(40, rows.Count(row => row.Status == CaptureTimeShiftStatus.Shifted));
        Assert.Equal(CaptureTimeShiftStatus.NoCaptureDate, rows.Single(row => row.Path == undated).Status);
        Assert.Equal(("2024-05-01T10:07:00", "2024-05-01T11:07:00"), rows.Where(row => row.Path == dated[7]).Select(row => (row.Before, row.After)).Single());
        Assert.Equal("2024-05-02T00:30:00", rows.Single(row => row.Path == png).After);

        var result = writer.ShiftCaptureTimes(rows, shift, "Shift capture time");

        Assert.Empty(result.Failed);
        Assert.Equal(40, result.Changed.Count);
        for (var i = 0; i < dated.Count; i++)
        {
            Assert.Equal($"2024:05:01 11:{i:00}:00", ExifText(dated[i], ExifTag.DateTimeOriginal));
            Assert.Equal($"2024:05:01 11:{i:00}:00", ExifText(dated[i], ExifTag.DateTimeDigitized));
        }

        Assert.Equal(before[png], File.ReadAllBytes(png));
        var sidecar = XDocument.Load(png + ".xmp").ToString();
        Assert.Contains("2024-05-02T00:30:00", sidecar);
        Assert.DoesNotContain("2024-05-01T23:30:00", sidecar);
        Assert.Equal(before[undated], File.ReadAllBytes(undated));

        Assert.Equal((40, 0), writer.Undo(result.BatchId));
        foreach (var path in all)
            Assert.Equal(before[path], File.ReadAllBytes(path));
        Assert.Contains("2024-05-01T23:30:00", File.ReadAllText(png + ".xmp"));
    }

    [Fact]
    public void Plan_RefusesResultsBefore1826OrInTheFuture_AndTheParserTakesDaysHoursAndMinutes()
    {
        Assert.True(CaptureTimeShift.TryParse("-2d 3:30", out var back));
        Assert.Equal(-new TimeSpan(2, 3, 30, 0), back);
        Assert.True(CaptureTimeShift.TryParse("2", out var two));
        Assert.Equal(TimeSpan.FromHours(2), two);
        Assert.False(CaptureTimeShift.TryParse("0:00", out _));
        Assert.False(CaptureTimeShift.TryParse("+1:75", out _));
        Assert.False(CaptureTimeShift.TryParse("99999d", out _));

        Assert.True(CaptureTimeShift.TryParse("-36000d", out var farBack));
        var dates = new Dictionary<string, string?> { ["old.jpg"] = "1900-01-01T00:00:00", ["new.jpg"] = "2026-12-20T08:00:00+02:00" };
        var rows = CaptureTimeShift.Plan(dates.Keys, farBack, path => dates[path], today: new DateTime(2026, 12, 25));
        Assert.Equal(CaptureTimeShiftStatus.OutOfRange, rows[0].Status);
        Assert.Equal(CaptureTimeShiftStatus.Shifted, rows[1].Status);
        Assert.EndsWith("+02:00", rows[1].After);

        var forward = CaptureTimeShift.Plan(dates.Keys, TimeSpan.FromDays(30), path => dates[path], today: new DateTime(2026, 12, 25));
        Assert.Equal("1900-01-31T00:00:00", forward[0].After);
        Assert.Equal(CaptureTimeShiftStatus.OutOfRange, forward[1].Status);
    }

    private static string WriteJpeg(string path, DateTime? taken)
    {
        WriteImage(path, taken, MagickFormat.Jpeg);
        return path;
    }

    private static void WriteImage(string path, DateTime? taken, MagickFormat format)
    {
        using var image = new MagickImage(MagickColors.SteelBlue, 16, 16);
        if (taken is { } date)
        {
            var exif = new ExifProfile();
            var text = date.ToString("yyyy:MM:dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            exif.SetValue(ExifTag.DateTimeOriginal, text);
            exif.SetValue(ExifTag.DateTimeDigitized, text);
            image.SetProfile(exif);
        }

        image.Write(path, format);
    }

    private static string? ExifText(string path, ExifTag<string> tag)
    {
        using var image = new MagickImage(path);
        return image.GetExifProfile()?.GetValue(tag)?.Value?.TrimEnd('\0');
    }
}
