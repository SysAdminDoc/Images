using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using ImageMagick;

namespace Images.Services;

/// <summary>
/// I-04 / NEXT-11 defensive scaffolding — wraps <see cref="DateTimeOffset"/> for metadata
/// display. EXIF's <c>DateTimeOriginal</c> is local-time-string-no-timezone; <c>OffsetTimeOriginal</c>
/// (2016+) carries the offset. Parsing both into one type at ingest lets later UI never
/// accidentally assume UTC or local-without-offset.
/// Actual EXIF parsing lands in v0.2.x when the metadata overlay ships; this type is the
/// beachhead so we never bake <see cref="DateTime"/> into a signature that'll need a compat
/// break to swap later.
/// </summary>
public readonly struct MetadataDate : IEquatable<MetadataDate>
{
    /// <summary>The instant + offset. Null means "no date metadata on this file".</summary>
    public DateTimeOffset? Value { get; }

    /// <summary>True when the original source had an explicit timezone (EXIF <c>OffsetTimeOriginal</c>).</summary>
    public bool HasOffset { get; }

    public MetadataDate(DateTimeOffset value, bool hasOffset)
    {
        Value = value;
        HasOffset = hasOffset;
    }

    public static MetadataDate None => default;

    public bool HasValue => Value.HasValue;

    /// <summary>
    /// Format for display. Uses the supplied culture's short date + long time; appends UTC
    /// offset (e.g. "+02:00") only if the source metadata actually carried one — otherwise it'd
    /// be a fiction.
    /// </summary>
    public string ToDisplay(CultureInfo? culture = null)
    {
        if (!Value.HasValue) return "—";
        culture ??= CultureInfo.CurrentCulture;
        var local = Value.Value;
        var datePart = local.ToString(culture.DateTimeFormat.ShortDatePattern, culture);
        var timePart = local.ToString(culture.DateTimeFormat.LongTimePattern, culture);
        return HasOffset
            ? $"{datePart} {timePart} {FormatOffset(local.Offset)}"
            : $"{datePart} {timePart}";
    }

    /// <summary>
    /// The capture date: DateTimeOriginal with OffsetTimeOriginal, and when the file has none,
    /// DateTimeDigitized with OffsetTimeDigitized. Scans and exports often carry only the second.
    /// The library, the Details pane, rename patterns and GPX matching all use this one rule.
    /// Callers that need the profile's bytes take them before calling this.
    /// </summary>
    public static MetadataDate FromExif(IExifProfile? exif)
    {
        if (exif is null) return None;

        var original = TryFromExif(
            ImageMetadataService.Clean(exif.GetValue(ExifTag.DateTimeOriginal)?.Value),
            ImageMetadataService.Clean(exif.GetValue(ExifTag.OffsetTimeOriginal)?.Value));
        return original.HasValue
            ? original
            : TryFromExif(
                ImageMetadataService.Clean(exif.GetValue(ExifTag.DateTimeDigitized)?.Value),
                ImageMetadataService.Clean(exif.GetValue(ExifTag.OffsetTimeDigitized)?.Value));
    }

    // A full date with optional time, standing alone in the name: IMG-20240131-WA0007,
    // Screenshot_20240131-101500, PXL_20240131_101500123, 2024-01-31 10.15.00.
    private static readonly Regex FileNameDatePattern = new(
        @"(?<!\d)(?<y>(?:19|20)\d{2})[-_.]?(?<mo>0[1-9]|1[0-2])[-_.]?(?<d>0[1-9]|[12]\d|3[01])" +
        @"(?:[-_ T.]?(?<h>[01]\d|2[0-3])[-_.:]?(?<mi>[0-5]\d)[-_.:]?(?<s>[0-5]\d)(?:\d{3})?)?(?!\d)",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        TimeSpan.FromMilliseconds(100));

    /// <summary>
    /// The last fallback after <see cref="FromExif"/> (V140-235): messaging apps strip the EXIF date
    /// and leave it in the name. Only a full, real calendar date counts (February 30 and month 13
    /// don't), and never one in the future. The time is local with no offset, like EXIF's.
    /// </summary>
    public static MetadataDate FromFileName(string? path, DateTime? today = null)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrEmpty(name))
            return None;

        var latest = (today ?? DateTime.Today).AddDays(1);
        try
        {
            foreach (Match match in FileNameDatePattern.Matches(name))
            {
                var year = int.Parse(match.Groups["y"].Value, CultureInfo.InvariantCulture);
                var month = int.Parse(match.Groups["mo"].Value, CultureInfo.InvariantCulture);
                var day = int.Parse(match.Groups["d"].Value, CultureInfo.InvariantCulture);
                if (day > DateTime.DaysInMonth(year, month))
                    continue;

                var date = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Local);
                if (match.Groups["h"].Success)
                {
                    date = date.Add(new TimeSpan(
                        int.Parse(match.Groups["h"].Value, CultureInfo.InvariantCulture),
                        int.Parse(match.Groups["mi"].Value, CultureInfo.InvariantCulture),
                        int.Parse(match.Groups["s"].Value, CultureInfo.InvariantCulture)));
                }

                if (date < latest)
                    return new MetadataDate(new DateTimeOffset(date), hasOffset: false);
            }
        }
        catch (RegexMatchTimeoutException)
        {
        }

        return None;
    }

    /// <summary>
    /// Parse an EXIF-style "yyyy:MM:dd HH:mm:ss" + optional offset string into a MetadataDate.
    /// Returns <see cref="None"/> if parsing fails — callers should treat that as "no date".
    /// </summary>
    public static MetadataDate TryFromExif(string? dateTimeOriginal, string? offsetTimeOriginal)
    {
        if (string.IsNullOrWhiteSpace(dateTimeOriginal)) return None;
        // EXIF uses colon separators for the date portion; convert to ISO for parsing.
        var normalized = dateTimeOriginal.Length >= 10
            ? dateTimeOriginal[..4] + "-" + dateTimeOriginal[5..7] + "-" + dateTimeOriginal[8..]
            : dateTimeOriginal;

        if (!string.IsNullOrWhiteSpace(offsetTimeOriginal))
        {
            if (DateTimeOffset.TryParseExact(
                    normalized + " " + offsetTimeOriginal,
                    "yyyy-MM-dd HH:mm:ss zzz",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal,
                    out var dto))
            {
                return new MetadataDate(dto, hasOffset: true);
            }
        }

        if (DateTime.TryParseExact(
                normalized,
                "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,
                out var dt))
        {
            return new MetadataDate(new DateTimeOffset(dt), hasOffset: false);
        }

        return None;
    }

    public bool Equals(MetadataDate other) => Value == other.Value && HasOffset == other.HasOffset;
    public override bool Equals(object? obj) => obj is MetadataDate m && Equals(m);
    public override int GetHashCode() => HashCode.Combine(Value, HasOffset);
    public static bool operator ==(MetadataDate a, MetadataDate b) => a.Equals(b);
    public static bool operator !=(MetadataDate a, MetadataDate b) => !a.Equals(b);

    private static string FormatOffset(TimeSpan offset)
    {
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        var magnitude = offset.Duration();
        return $"{sign}{magnitude:hh\\:mm}";
    }
}
