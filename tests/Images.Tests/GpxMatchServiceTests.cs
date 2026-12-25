using System.IO;
using System.Text;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class GpxMatchServiceTests
{
    private const string Track = """
        <?xml version="1.0" encoding="UTF-8"?>
        <gpx version="1.1" creator="test" xmlns="http://www.topografix.com/GPX/1/1">
          <trk><trkseg>
            <trkpt lat="45.0" lon="-122.0"><ele>100</ele><time>2026-06-01T10:00:00Z</time></trkpt>
            <trkpt lat="45.1" lon="-122.2"><ele>200</ele><time>2026-06-01T10:02:00Z</time></trkpt>
            <trkpt lat="46.0" lon="-123.0"><time>2026-06-01T10:20:00Z</time></trkpt>
            <trkpt lat="47.0" lon="-124.0"></trkpt>
          </trkseg></trk>
        </gpx>
        """;

    private static GpxTrack LoadTrack()
        => new("track.gpx", GpxMatchService.ReadPoints(new MemoryStream(Encoding.UTF8.GetBytes(Track))));

    private static DateTimeOffset Utc(int hour, int minute) => new(2026, 6, 1, hour, minute, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("""<trkpt lat="45.1" lon="-122.1"><ele>150</ele></trkpt>""")]
    [InlineData("""<trkpt lat="north" lon="-122.1"><time>2026-06-01T10:01:00Z</time></trkpt>""")]
    [InlineData("""<trkpt lat="45.1" lon="-122.1"/>""")]
    public void ReadPoints_ABadPoint_CostsOnlyItself(string bad)
    {
        var gpx = $"""
            <gpx version="1.1" xmlns="http://www.topografix.com/GPX/1/1"><trk><trkseg>
            <trkpt lat="45.0" lon="-122.0"><time>2026-06-01T10:00:00Z</time></trkpt>
            {bad}
            <trkpt lat="45.2" lon="-122.2"><time>2026-06-01T10:02:00Z</time></trkpt>
            <trkpt lat="45.3" lon="-122.3"><time>2026-06-01T10:03:00Z</time></trkpt>
            <trkpt lat="45.4" lon="-122.4"><time>2026-06-01T10:04:00Z</time></trkpt>
            </trkseg></trk></gpx>
            """;

        var points = GpxMatchService.ReadPoints(new MemoryStream(Encoding.UTF8.GetBytes(gpx)));

        Assert.Equal([45.0, 45.2, 45.3, 45.4], points.Select(point => point.Latitude));
    }

    [Fact]
    public void Match_InterpolatesInsideTheTrackAndListsTheRest()
    {
        var track = LoadTrack();
        Assert.Equal(3, track.Points.Count);
        var gap = GpxMatchService.DefaultMaxGap;

        var middle = GpxMatchService.Match(track, "a.jpg", Utc(10, 1), TimeSpan.Zero, gap);
        Assert.Equal(GpxMatchStatus.Matched, middle.Status);
        Assert.Equal(45.05, middle.Latitude!.Value, 6);
        Assert.Equal(-122.1, middle.Longitude!.Value, 6);
        Assert.Equal(150, middle.Elevation!.Value, 6);
        // Halfway along, about 4.6 miles of track lie on each side of the photo.
        Assert.InRange(middle.DistanceMeters!.Value, 9_000, 10_000);

        // The camera ran an hour behind: 9:01 on its clock plus one hour is 10:01 on the track.
        var shifted = GpxMatchService.Match(track, "b.jpg", Utc(9, 1), TimeSpan.FromHours(1), gap);
        Assert.Equal(middle with { Path = "b.jpg" }, shifted);
        Assert.Equal(GpxMatchStatus.OutsideTrack, GpxMatchService.Match(track, "b.jpg", Utc(9, 1), TimeSpan.Zero, gap).Status);

        Assert.Equal(GpxMatchStatus.InGap, GpxMatchService.Match(track, "c.jpg", Utc(10, 10), TimeSpan.Zero, gap).Status);
        Assert.Equal(GpxMatchStatus.Matched, GpxMatchService.Match(track, "c.jpg", Utc(10, 10), TimeSpan.Zero, TimeSpan.FromMinutes(20)).Status);
        Assert.Equal(GpxMatchStatus.OutsideTrack, GpxMatchService.Match(track, "d.jpg", Utc(10, 21), TimeSpan.Zero, gap).Status);
        Assert.Equal(GpxMatchStatus.NoCaptureTime, GpxMatchService.Match(track, "e.jpg", null, TimeSpan.Zero, gap).Status);

        Assert.True(GpxMatchService.TryParseOffset("-0:05:30", out var offset));
        Assert.Equal(TimeSpan.FromSeconds(-330), offset);
        Assert.False(GpxMatchService.TryParseOffset("soon", out _));

        // More hours than a TimeSpan holds, and a camera clock at the first day of the calendar.
        Assert.False(GpxMatchService.TryParseOffset("999999999", out _));
        Assert.Equal(GpxMatchStatus.OutsideTrack, GpxMatchService.Match(track, "f.jpg", DateTimeOffset.MinValue, TimeSpan.FromHours(-1), gap).Status);
    }

    [Fact]
    public void Apply_WritesMatchedPhotosAsOneGroupThatOneUndoPutsBack()
    {
        using var temp = TestDirectory.Create();
        var jpeg = Path.Combine(temp.Path, "camera.jpg");
        using (var image = new MagickImage(MagickColors.SteelBlue, 16, 8))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.DateTimeOriginal, "2026:06:01 10:01:00");
            exif.SetValue(ExifTag.OffsetTimeOriginal, "+00:00");
            image.SetProfile(exif);
            image.Write(jpeg);
        }
        var png = Path.Combine(temp.Path, "scan.png");
        var outside = Path.Combine(temp.Path, "later.png");
        foreach (var path in new[] { png, outside })
        {
            using var image = new MagickImage(MagickColors.Gold, 16, 8);
            image.Write(path);
        }

        Assert.Equal((Utc(10, 1), false), GpxMatchService.ReadFacts(jpeg));
        var times = new Dictionary<string, DateTimeOffset> { [png] = Utc(10, 0), [outside] = Utc(11, 0) };
        var matches = GpxMatchService.Preview(
            LoadTrack(),
            [jpeg, png, outside],
            TimeSpan.Zero,
            GpxMatchService.DefaultMaxGap,
            replaceExisting: false,
            path => path == jpeg ? GpxMatchService.ReadFacts(path) : (times[path], false));
        Assert.Equal(
            [GpxMatchStatus.Matched, GpxMatchStatus.Matched, GpxMatchStatus.OutsideTrack],
            matches.Select(match => match.Status));

        var writer = JpegMetadataRewriteTests.Writer(temp.Path);
        var result = GpxMatchService.Apply(writer, matches, "GPX");

        Assert.Equal([jpeg, png], result.Changed);
        Assert.Empty(result.Failed);
        Assert.Equal((Utc(10, 1), true), GpxMatchService.ReadFacts(jpeg));
        Assert.Equal("45, -122, 100", MetadataWriteService.Read(png)[MetadataField.Location]);
        Assert.False(MetadataWriteService.Read(outside).ContainsKey(MetadataField.Location));
        // A photo that now has a location is left alone on the next run unless asked to replace it.
        Assert.Equal(GpxMatchStatus.HasLocation, GpxMatchService.Preview(
            LoadTrack(), [jpeg], TimeSpan.Zero, GpxMatchService.DefaultMaxGap, false, GpxMatchService.ReadFacts)[0].Status);

        Assert.Equal((2, 0), writer.Undo(result.BatchId));
        Assert.False(GpxMatchService.ReadFacts(jpeg).HasLocation);
        Assert.False(MetadataWriteService.Read(png).ContainsKey(MetadataField.Location));
    }
}
