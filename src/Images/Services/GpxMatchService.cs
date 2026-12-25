using System.Globalization;
using System.IO;
using System.Xml;
using ImageMagick;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>A track point with a time. Elevation is in meters when the file has one.</summary>
public sealed record GpxPoint(DateTimeOffset Time, double Latitude, double Longitude, double? Elevation);

/// <summary>Every timed point of a GPX file's tracks, oldest first.</summary>
public sealed record GpxTrack(string Path, IReadOnlyList<GpxPoint> Points)
{
    public DateTimeOffset Start => Points[0].Time;
    public DateTimeOffset End => Points[^1].Time;
}

public enum GpxMatchStatus
{
    Matched,
    OutsideTrack,
    InGap,
    NoCaptureTime,
    HasLocation,
}

/// <summary>
/// One photo's result. <see cref="Time"/> is the capture time after the camera clock offset;
/// <see cref="DistanceMeters"/> is how far the position lies from the nearest real track point.
/// </summary>
public sealed record GpxMatch(
    string Path,
    DateTimeOffset? Time,
    GpxMatchStatus Status,
    double? Latitude = null,
    double? Longitude = null,
    double? Elevation = null,
    double? DistanceMeters = null);

/// <summary>
/// V40-33: places photos from a camera without GPS on a phone, watch or logger track. A photo's
/// capture time plus the camera clock offset is looked up in the track, and the position is
/// interpolated between the two points around it when they are no further apart than the max
/// gap. Photos outside the track, in a longer gap or without a capture time are listed and left
/// alone. Every write in one run shares a Recovery Center group, so one Undo puts all back.
/// </summary>
public static class GpxMatchService
{
    public static readonly TimeSpan DefaultMaxGap = TimeSpan.FromMinutes(5);

    // A day logged every second is about 86,400 points and 15 MB; this leaves room for long trips
    // while keeping a hostile file from filling memory.
    internal const long MaxTrackBytes = 512L * 1024 * 1024;
    internal const int MaxPoints = 5_000_000;

    private const double EarthRadiusMeters = 6_371_008.8;
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(GpxMatchService));

    public static GpxTrack LoadTrack(string path)
    {
        var info = new FileInfo(path);
        if (info.Length > MaxTrackBytes)
            throw new InvalidDataException(Strings.Format(nameof(Strings.GpxMatchTooLargeFormat), MaxTrackBytes / (1024 * 1024)));

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new GpxTrack(path, ReadPoints(stream));
    }

    /// <summary>
    /// Reads every <c>trkpt</c> that has a time, from any GPX version, streaming. DTDs and external
    /// entities are refused. Points come back sorted by time with exact duplicates dropped.
    /// </summary>
    internal static IReadOnlyList<GpxPoint> ReadPoints(Stream stream)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = true,
        };

        var points = new List<GpxPoint>();
        using var reader = XmlReader.Create(stream, settings);
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "trkpt")
                continue;

            var point = ReadPoint(reader);
            if (point is null)
                continue;
            if (points.Count >= MaxPoints)
                throw new InvalidDataException(Strings.Format(nameof(Strings.GpxMatchTooManyPointsFormat), MaxPoints));
            points.Add(point);
        }

        if (points.Count == 0)
            throw new InvalidDataException(Strings.GpxMatchEmptyTrack);

        points.Sort((a, b) => a.Time.CompareTo(b.Time));
        var unique = new List<GpxPoint>(points.Count) { points[0] };
        for (var i = 1; i < points.Count; i++)
        {
            if (points[i].Time != unique[^1].Time)
                unique.Add(points[i]);
        }
        return unique;
    }

    private static GpxPoint? ReadPoint(XmlReader reader)
    {
        if (!TryDegrees(reader.GetAttribute("lat"), 90, out var latitude) ||
            !TryDegrees(reader.GetAttribute("lon"), 180, out var longitude))
        {
            reader.Skip();
            return null;
        }

        DateTimeOffset? time = null;
        double? elevation = null;
        if (!reader.IsEmptyElement)
        {
            using var point = reader.ReadSubtree();
            point.Read();
            point.Read();
            // ReadElementContentAsString and Skip both leave the reader on the next node already,
            // so only a node neither of them consumed takes a plain Read.
            while (!point.EOF)
            {
                if (point.NodeType != XmlNodeType.Element || point.Depth != 1)
                {
                    point.Read();
                }
                else if (point.LocalName == "time")
                {
                    time = ParseTime(point.ReadElementContentAsString());
                }
                else if (point.LocalName == "ele")
                {
                    if (double.TryParse(point.ReadElementContentAsString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ele) &&
                        double.IsFinite(ele))
                        elevation = ele;
                }
                else
                {
                    point.Skip();
                }
            }
        }

        return time is null ? null : new GpxPoint(time.Value, latitude, longitude, elevation);
    }

    private static bool TryDegrees(string? text, double limit, out double value)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
           double.IsFinite(value) &&
           Math.Abs(value) <= limit;

    // GPX times are xsd:dateTime, normally UTC with a Z. A time with no zone is read as UTC too,
    // which is what loggers that leave it off mean.
    private static DateTimeOffset? ParseTime(string text)
        => DateTimeOffset.TryParse(
               text.Trim(),
               CultureInfo.InvariantCulture,
               DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
               out var time)
            ? time
            : null;

    /// <summary>
    /// Parses a camera clock offset like "+1:00", "-0:05:30", "2" (hours) or "" (none).
    /// The offset is added to each photo's time.
    /// </summary>
    public static bool TryParseOffset(string? text, out TimeSpan offset)
    {
        offset = TimeSpan.Zero;
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0)
            return true;

        var negative = trimmed[0] == '-';
        if (trimmed[0] is '+' or '-')
            trimmed = trimmed[1..].Trim();

        TimeSpan magnitude;
        if (int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var hours))
        {
            // Before FromHours, which throws on a number of hours no TimeSpan can hold.
            if (hours > 48)
                return false;
            magnitude = TimeSpan.FromHours(hours);
        }
        else if (!TimeSpan.TryParseExact(trimmed, [@"h\:mm", @"h\:mm\:ss", @"hh\:mm", @"hh\:mm\:ss"], CultureInfo.InvariantCulture, out magnitude))
            return false;

        if (magnitude > TimeSpan.FromDays(2))
            return false;
        offset = negative ? -magnitude : magnitude;
        return true;
    }

    /// <summary>Finds the position for a photo taken at <paramref name="captured"/>.</summary>
    public static GpxMatch Match(GpxTrack track, string path, DateTimeOffset? captured, TimeSpan offset, TimeSpan maxGap)
    {
        if (captured is null)
            return new GpxMatch(path, null, GpxMatchStatus.NoCaptureTime);

        // A camera clock that was never set can sit at the first or last year the calendar has.
        DateTimeOffset time;
        try
        {
            time = captured.Value + offset;
        }
        catch (ArgumentOutOfRangeException)
        {
            return new GpxMatch(path, captured, GpxMatchStatus.OutsideTrack);
        }

        var points = track.Points;
        if (time < track.Start || time > track.End)
            return new GpxMatch(path, time, GpxMatchStatus.OutsideTrack);

        // The last point at or before the time; the track is sorted, so a binary search finds it.
        int lo = 0, hi = points.Count - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (points[mid].Time <= time)
                lo = mid;
            else
                hi = mid - 1;
        }

        var before = points[lo];
        if (before.Time == time)
            return Matched(path, time, before.Latitude, before.Longitude, before.Elevation, 0);

        var after = points[lo + 1];
        if (after.Time - before.Time > maxGap)
            return new GpxMatch(path, time, GpxMatchStatus.InGap);

        var fraction = (time - before.Time).TotalMilliseconds / (after.Time - before.Time).TotalMilliseconds;
        var latitude = before.Latitude + (after.Latitude - before.Latitude) * fraction;
        var longitude = InterpolateLongitude(before.Longitude, after.Longitude, fraction);
        double? elevation = before.Elevation is { } a && after.Elevation is { } b ? a + (b - a) * fraction : before.Elevation ?? after.Elevation;
        var nearest = fraction <= 0.5 ? before : after;
        return Matched(path, time, latitude, longitude, elevation, DistanceMeters(latitude, longitude, nearest.Latitude, nearest.Longitude));
    }

    private static GpxMatch Matched(string path, DateTimeOffset time, double latitude, double longitude, double? elevation, double distance)
        => new(path, time, GpxMatchStatus.Matched, latitude, longitude, elevation, distance);

    // Takes the short way across the antimeridian, so 179.9 to -179.9 doesn't sweep the globe.
    private static double InterpolateLongitude(double from, double to, double fraction)
    {
        var delta = to - from;
        if (delta > 180) delta -= 360;
        else if (delta < -180) delta += 360;
        var value = from + delta * fraction;
        if (value > 180) value -= 360;
        else if (value < -180) value += 360;
        return value;
    }

    /// <summary>Great-circle distance in meters (haversine).</summary>
    public static double DistanceMeters(double lat1, double lon1, double lat2, double lon2)
    {
        static double Radians(double degrees) => degrees * Math.PI / 180;
        var dLat = Radians(lat2 - lat1);
        var dLon = Radians(lon2 - lon1);
        var h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(Radians(lat1)) * Math.Cos(Radians(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * EarthRadiusMeters * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }

    /// <summary>
    /// Matches every photo. A photo that already has a location is listed as such and left
    /// alone unless <paramref name="replaceExisting"/> is set.
    /// </summary>
    public static IReadOnlyList<GpxMatch> Preview(
        GpxTrack track,
        IEnumerable<string> paths,
        TimeSpan offset,
        TimeSpan maxGap,
        bool replaceExisting,
        Func<string, (DateTimeOffset? Captured, bool HasLocation)> readFacts,
        CancellationToken cancellationToken = default)
    {
        var matches = new List<GpxMatch>();
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (captured, hasLocation) = readFacts(path);
            var match = Match(track, path, captured, offset, maxGap);
            if (match.Status == GpxMatchStatus.Matched && hasLocation && !replaceExisting)
                match = match with { Status = GpxMatchStatus.HasLocation };
            matches.Add(match);
        }
        return matches;
    }

    /// <summary>
    /// Reads the capture time (EXIF DateTimeOriginal with OffsetTimeOriginal; a time with no
    /// offset is the PC's local time, as the camera's clock usually is) and whether the photo
    /// already has a location, embedded or in its sidecar.
    /// </summary>
    public static (DateTimeOffset? Captured, bool HasLocation) ReadFacts(string path)
    {
        DateTimeOffset? captured = null;
        var hasLocation = false;
        try
        {
            if (!SupportedImageFormats.RequiresGhostscript(path) && !SupportedImageFormats.IsArchive(path))
            {
                using var image = MagickSafeReader.Ping(path, new MagickReadSettings { FrameIndex = 0, FrameCount = 1 });
                var exif = image.GetExifProfile();
                if (exif is not null)
                {
                    // Before any value is read, or the copy comes back without the values the library set aside.
                    var exifBytes = exif.ToByteArray();
                    captured = MetadataDate.TryFromExif(
                        exif.GetValue(ExifTag.DateTimeOriginal)?.Value?.Trim(),
                        exif.GetValue(ExifTag.OffsetTimeOriginal)?.Value?.Trim()).Value;
                    hasLocation = (exif.GetValue(ExifTag.GPSLatitude) is not null && exif.GetValue(ExifTag.GPSLongitude) is not null) ||
                                  MetadataWriteService.TryReadExifLocation(exifBytes, out _);
                }
            }

            var fields = MetadataWriteService.Read(path);
            if (!hasLocation && fields.TryGetValue(MetadataField.Location, out var location) && location.Length > 0)
                hasLocation = true;
            if (captured is null &&
                fields.TryGetValue(MetadataField.CaptureDate, out var date) &&
                DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed))
                captured = parsed;
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or XmlException or InvalidDataException)
        {
            Log.LogInformation(ex, "Could not read the capture time of {Path}", path);
        }
        return (captured, hasLocation);
    }

    /// <summary>Writes every matched position as one Recovery Center group.</summary>
    public static MetadataBatchResult Apply(MetadataWriteService writer, IEnumerable<GpxMatch> matches, string title, CancellationToken cancellationToken = default)
    {
        var batchId = Guid.NewGuid().ToString("N");
        using var copies = WritebackGuardService.BeginBatch();
        var changed = new List<string>();
        var failed = new List<MetadataWriteFailure>();
        var unchanged = 0;
        foreach (var match in matches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (match is not { Status: GpxMatchStatus.Matched, Latitude: { } latitude, Longitude: { } longitude })
                continue;

            var value = new GpsText(latitude, longitude, match.Elevation).ToText();
            try
            {
                if (writer.Write(match.Path, new Dictionary<MetadataField, string> { [MetadataField.Location] = value }, title, batchId).Changed)
                    changed.Add(match.Path);
                else
                    unchanged++;
            }
            catch (Exception ex) when (MetadataWriteService.IsWriteFailure(ex))
            {
                Log.LogWarning(ex, "Could not write the location of {Path}", match.Path);
                failed.Add(new MetadataWriteFailure(match.Path, ex.Message));
            }
        }
        return new MetadataBatchResult(batchId, changed, unchanged, failed) { BackupNote = copies.OverCapNote };
    }

    /// <summary>A distance in feet and miles, or meters and kilometers in metric regions.</summary>
    public static string FormatDistance(double meters, bool metric)
    {
        if (metric)
        {
            return meters < 1000
                ? Strings.Format(nameof(Strings.GpxMatchMetersFormat), Math.Round(meters))
                : Strings.Format(nameof(Strings.GpxMatchKilometersFormat), meters / 1000);
        }

        var feet = meters / 0.3048;
        return feet < 1000
            ? Strings.Format(nameof(Strings.GpxMatchFeetFormat), Math.Round(feet))
            : Strings.Format(nameof(Strings.GpxMatchMilesFormat), meters / 1609.344);
    }
}
