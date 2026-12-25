using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Images.Localization;

namespace Images.Services;

/// <summary>A descriptive field Images can write, embedded in a JPEG or in the sidecar of any other file.</summary>
public enum MetadataField
{
    Creator,
    Copyright,
    CopyrightStatus,
    RightsUrl,
    UsageTerms,
    Credit,
    Source,
    ContactEmail,
    ContactWebsite,
    ContactPhone,
    ContactAddress,
    ContactCity,
    ContactRegion,
    ContactPostalCode,
    ContactCountry,
    Title,
    Description,
    Keywords,
    City,
    State,
    Country,
    CaptureDate,
    Location
}

/// <summary>How a field is kept in XMP.</summary>
internal enum XmpValueKind
{
    Text,
    LanguageAlternative,
    OrderedList,
    UnorderedList,
    Boolean,
    ContactInfo,
    Date,
    Location
}

/// <summary>
/// Where a field lives: its XMP property and, for the fields IPTC has, its dataset in record 2.
/// <paramref name="Copy"/> is a second XMP property other programs read, kept with the same value.
/// </summary>
internal sealed record MetadataFieldInfo(
    MetadataField Field,
    XName XmpName,
    XmpValueKind Kind,
    byte IptcDataSet = 0,
    bool InTemplate = true,
    XName? Copy = null)
{
    public string Label => MetadataFields.Label(Field);

    public bool IsList => Kind is XmpValueKind.OrderedList or XmpValueKind.UnorderedList;

    // Keywords are separated by commas, as Lightroom shows them; names by semicolons, since a name can hold a comma.
    public char Separator => Kind == XmpValueKind.UnorderedList ? ',' : ';';
}

/// <summary>
/// The fields, in panel order, mapped the way Lightroom, Bridge and digiKam store them (IPTC Photo
/// Metadata Standard). A value is plain text; an empty value means the field is absent.
/// </summary>
public static class MetadataFields
{
    internal static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    internal static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    internal static readonly XNamespace XmpRights = "http://ns.adobe.com/xap/1.0/rights/";
    internal static readonly XNamespace Photoshop = "http://ns.adobe.com/photoshop/1.0/";
    internal static readonly XNamespace IptcCore = "http://iptc.org/std/Iptc4xmpCore/1.0/xmlns/";
    internal static readonly XNamespace Exif = "http://ns.adobe.com/exif/1.0/";

    internal static readonly IReadOnlyList<MetadataFieldInfo> All =
    [
        new(MetadataField.Creator, Dc + "creator", XmpValueKind.OrderedList, IptcDataSet: 80),
        new(MetadataField.Copyright, Dc + "rights", XmpValueKind.LanguageAlternative, IptcDataSet: 116),
        new(MetadataField.CopyrightStatus, XmpRights + "Marked", XmpValueKind.Boolean),
        new(MetadataField.RightsUrl, XmpRights + "WebStatement", XmpValueKind.Text),
        new(MetadataField.UsageTerms, XmpRights + "UsageTerms", XmpValueKind.LanguageAlternative),
        new(MetadataField.Credit, Photoshop + "Credit", XmpValueKind.Text, IptcDataSet: 110),
        new(MetadataField.Source, Photoshop + "Source", XmpValueKind.Text, IptcDataSet: 115),
        new(MetadataField.ContactEmail, IptcCore + "CiEmailWork", XmpValueKind.ContactInfo),
        new(MetadataField.ContactWebsite, IptcCore + "CiUrlWork", XmpValueKind.ContactInfo),
        new(MetadataField.ContactPhone, IptcCore + "CiTelWork", XmpValueKind.ContactInfo),
        new(MetadataField.ContactAddress, IptcCore + "CiAdrExtadr", XmpValueKind.ContactInfo),
        new(MetadataField.ContactCity, IptcCore + "CiAdrCity", XmpValueKind.ContactInfo),
        new(MetadataField.ContactRegion, IptcCore + "CiAdrRegion", XmpValueKind.ContactInfo),
        new(MetadataField.ContactPostalCode, IptcCore + "CiAdrPcode", XmpValueKind.ContactInfo),
        new(MetadataField.ContactCountry, IptcCore + "CiAdrCtry", XmpValueKind.ContactInfo),
        new(MetadataField.Title, Dc + "title", XmpValueKind.LanguageAlternative, IptcDataSet: 5, InTemplate: false),
        new(MetadataField.Description, Dc + "description", XmpValueKind.LanguageAlternative, IptcDataSet: 120, InTemplate: false),
        new(MetadataField.Keywords, Dc + "subject", XmpValueKind.UnorderedList, IptcDataSet: 25, InTemplate: false),
        new(MetadataField.City, Photoshop + "City", XmpValueKind.Text, IptcDataSet: 90, InTemplate: false),
        new(MetadataField.State, Photoshop + "State", XmpValueKind.Text, IptcDataSet: 95, InTemplate: false),
        new(MetadataField.Country, Photoshop + "Country", XmpValueKind.Text, IptcDataSet: 101, InTemplate: false),
        new(MetadataField.CaptureDate, Exif + "DateTimeOriginal", XmpValueKind.Date, IptcDataSet: 55, InTemplate: false, Copy: Photoshop + "DateCreated"),
        new(MetadataField.Location, Exif + "GPSLatitude", XmpValueKind.Location, InTemplate: false)
    ];

    /// <summary>The fields the details panel edits for one photo, in its order.</summary>
    public static IReadOnlyList<MetadataField> DetailFields { get; } =
    [
        MetadataField.Title,
        MetadataField.Description,
        MetadataField.Keywords,
        MetadataField.Creator,
        MetadataField.Copyright,
        MetadataField.City,
        MetadataField.State,
        MetadataField.Country,
        MetadataField.CaptureDate,
        MetadataField.Location
    ];

    /// <summary>The copyright status values: XMP's Marked flag is True, False or absent.</summary>
    public const string Copyrighted = "True";
    public const string PublicDomain = "False";

    internal static MetadataFieldInfo Info(MetadataField field) => All.First(info => info.Field == field);

    public static string Label(MetadataField field) => field switch
    {
        MetadataField.Creator => Strings.MetadataFieldCreator,
        MetadataField.Copyright => Strings.MetadataFieldCopyright,
        MetadataField.CopyrightStatus => Strings.MetadataFieldCopyrightStatus,
        MetadataField.RightsUrl => Strings.MetadataFieldRightsUrl,
        MetadataField.UsageTerms => Strings.MetadataFieldUsageTerms,
        MetadataField.Credit => Strings.MetadataFieldCredit,
        MetadataField.Source => Strings.MetadataFieldSource,
        MetadataField.ContactEmail => Strings.MetadataFieldContactEmail,
        MetadataField.ContactWebsite => Strings.MetadataFieldContactWebsite,
        MetadataField.ContactPhone => Strings.MetadataFieldContactPhone,
        MetadataField.ContactAddress => Strings.MetadataFieldContactAddress,
        MetadataField.ContactCity => Strings.MetadataFieldContactCity,
        MetadataField.ContactRegion => Strings.MetadataFieldContactRegion,
        MetadataField.ContactPostalCode => Strings.MetadataFieldContactPostalCode,
        MetadataField.ContactCountry => Strings.MetadataFieldContactCountry,
        MetadataField.Title => Strings.MetadataFieldTitle,
        MetadataField.Description => Strings.MetadataFieldDescription,
        MetadataField.Keywords => Strings.MetadataFieldKeywords,
        MetadataField.City => Strings.MetadataFieldCity,
        MetadataField.State => Strings.MetadataFieldState,
        MetadataField.Country => Strings.MetadataFieldCountry,
        MetadataField.CaptureDate => Strings.MetadataFieldCaptureDate,
        MetadataField.Location => Strings.MetadataFieldLocation,
        _ => field.ToString()
    };

    /// <summary>A line shown under the field on how to fill it in, or empty.</summary>
    public static string Hint(MetadataField field) => field switch
    {
        MetadataField.Creator => Strings.MetadataFieldCreatorHint,
        MetadataField.Keywords => Strings.MetadataFieldKeywordsHint,
        MetadataField.CaptureDate => Strings.MetadataFieldCaptureDateHint,
        MetadataField.Location => Strings.MetadataFieldLocationHint,
        _ => ""
    };

    /// <summary>False for text the field can't hold, such as a date that isn't one. Empty is always valid.</summary>
    public static bool IsValid(MetadataField field, string? value)
        => string.IsNullOrWhiteSpace(value) || Info(field).Kind switch
        {
            XmpValueKind.Date => CaptureDateText.TryParse(value, out _),
            XmpValueKind.Location => GpsText.TryParse(value, out _),
            _ => true
        };

    /// <summary>What the field says when <see cref="IsValid"/> is false.</summary>
    public static string Problem(MetadataField field)
        => Info(field).Kind == XmpValueKind.Location ? Strings.MetadataFieldLocationInvalid : Strings.MetadataFieldCaptureDateInvalid;

    /// <summary>The stored value the way the panel shows it.</summary>
    public static string Display(MetadataField field, string value)
        => Info(field).Kind == XmpValueKind.Date ? value.Replace('T', ' ') : value;

    /// <summary>
    /// Trims the value and puts it in the one form it is stored and compared in. A date that can't
    /// be read becomes empty; check <see cref="IsValid"/> first where that matters.
    /// </summary>
    public static string Normalize(MetadataField field, string? value)
    {
        var text = (value ?? "").Trim();
        var info = Info(field);
        return info.Kind switch
        {
            _ when info.IsList => JoinList(info, SplitList(info, text)),
            XmpValueKind.Boolean => NormalizeBoolean(text),
            XmpValueKind.Date => CaptureDateText.TryParse(text, out var date) ? date.ToXmp() : "",
            XmpValueKind.Location => GpsText.TryParse(text, out var position) ? position.ToText() : "",
            _ => text
        };
    }

    /// <summary>The items of a list field. Keywords are listed once each.</summary>
    internal static IReadOnlyList<string> SplitList(MetadataFieldInfo info, string? value)
    {
        var items = (value ?? "").Split(info.Separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return info.Kind == XmpValueKind.UnorderedList
            ? items.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : items.ToList();
    }

    internal static string JoinList(MetadataFieldInfo info, IEnumerable<string> items)
        => string.Join(info.Separator + " ", items.Select(item => item.Trim()).Where(item => item.Length > 0));

    private static string NormalizeBoolean(string text)
        => text.Equals("true", StringComparison.OrdinalIgnoreCase) ? Copyrighted
            : text.Equals("false", StringComparison.OrdinalIgnoreCase) ? PublicDomain
            : "";
}

/// <summary>
/// A capture date as the panel takes it: year, month and day, a time, and an offset from UTC when
/// it is known. Stored the way XMP writes dates (2026-07-04T09:30:00, or 2026-07-04T09:30:00+02:00).
/// </summary>
internal readonly record struct CaptureDateText(DateTime Local, TimeSpan? Offset)
{
    private static readonly Regex Pattern = new(
        @"^(?<y>\d{4})[-:/.](?<m>\d{1,2})[-:/.](?<d>\d{1,2})(?:[ T]+(?<h>\d{1,2}):(?<min>\d{2})(?::(?<s>\d{2})(?:[.,]\d+)?)?)?\s*(?<z>Z|[+-]\d{2}:?\d{2})?$",
        RegexOptions.CultureInvariant);

    internal static bool TryParse(string? text, out CaptureDateText date)
    {
        date = default;
        var match = Pattern.Match((text ?? "").Trim());
        if (!match.Success)
            return false;

        int Number(string group) => match.Groups[group].Success ? int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) : 0;
        var (year, month, day, hour, minute, second) = (Number("y"), Number("m"), Number("d"), Number("h"), Number("min"), Number("s"));
        if (year < 1 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) || hour > 23 || minute > 59 || second > 59)
            return false;

        TimeSpan? offset = null;
        if (match.Groups["z"].Success)
        {
            var zone = match.Groups["z"].Value.Replace(":", "", StringComparison.Ordinal);
            if (zone != "Z")
            {
                var hours = int.Parse(zone.AsSpan(1, 2), CultureInfo.InvariantCulture);
                var minutes = int.Parse(zone.AsSpan(3, 2), CultureInfo.InvariantCulture);
                if (hours > 14 || minutes > 59)
                    return false;
                offset = new TimeSpan(hours, minutes, 0) * (zone[0] == '-' ? -1 : 1);
            }
            else
            {
                offset = TimeSpan.Zero;
            }
        }

        date = new CaptureDateText(new DateTime(year, month, day, hour, minute, second), offset);
        return true;
    }

    /// <summary>Reads IPTC's date (CCYYMMDD) and time (HHMMSS, with ±HHMM when the offset is known).</summary>
    internal static bool TryFromIptc(string? day, string? time, out CaptureDateText date)
    {
        date = default;
        if (day is not { Length: 8 } || !day.All(char.IsAsciiDigit))
            return false;

        var text = $"{day[..4]}-{day[4..6]}-{day[6..]}";
        if (time is { Length: >= 6 } && time[..6].All(char.IsAsciiDigit))
            text += $" {time[..2]}:{time[2..4]}:{time[4..6]}{time[6..]}";
        return TryParse(text, out date);
    }

    public string ToXmp() => Local.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + OffsetText(":");

    /// <summary>EXIF's DateTimeOriginal, and its OffsetTimeOriginal when the offset is known.</summary>
    public (string DateTime, string? Offset) ToExif()
        => (Local.ToString("yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture), Offset is null ? null : OffsetText(":"));

    /// <summary>IPTC's Date Created and Time Created.</summary>
    public (string Date, string Time) ToIptc()
        => (Local.ToString("yyyyMMdd", CultureInfo.InvariantCulture), Local.ToString("HHmmss", CultureInfo.InvariantCulture) + OffsetText(""));

    private string OffsetText(string separator)
    {
        if (Offset is not { } offset)
            return "";

        var magnitude = offset.Duration();
        return (offset < TimeSpan.Zero ? "-" : "+") + magnitude.Hours.ToString("00", CultureInfo.InvariantCulture) + separator + magnitude.Minutes.ToString("00", CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// A position as the panel takes it: latitude and longitude in decimal degrees (south and west
/// below zero), and a height in meters when known, like "45.5, -122.6" or "45.5, -122.6, 30".
/// </summary>
internal readonly record struct GpsText(double Latitude, double Longitude, double? Altitude)
{
    private const long ExifSecondScale = 10_000;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    internal static bool TryParse(string? text, out GpsText position)
    {
        position = default;
        var parts = (text ?? "").Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count == 4 && parts[3].Equals("m", StringComparison.OrdinalIgnoreCase))
            parts.RemoveAt(3);
        if (parts.Count == 3 && parts[2].EndsWith('m'))
            parts[2] = parts[2][..^1];
        if (parts.Count is not (2 or 3))
            return false;

        var numbers = new double[parts.Count];
        for (var i = 0; i < parts.Count; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, Invariant, out numbers[i]) || !double.IsFinite(numbers[i]))
                return false;
        }

        if (Math.Abs(numbers[0]) > 90 || Math.Abs(numbers[1]) > 180)
            return false;

        position = new GpsText(numbers[0], numbers[1], parts.Count == 3 ? numbers[2] : null);
        return true;
    }

    /// <summary>The stored form: six decimals, about ten centimeters.</summary>
    public string ToText()
        => Latitude.ToString("0.######", Invariant) + ", " + Longitude.ToString("0.######", Invariant) +
           (Altitude is { } altitude ? ", " + altitude.ToString("0.##", Invariant) : "");

    /// <summary>XMP's form, degrees and decimal minutes with the hemisphere: "45,30.0000000N".</summary>
    public string XmpLatitude => XmpCoordinate(Latitude, 'N', 'S');

    public string XmpLongitude => XmpCoordinate(Longitude, 'E', 'W');

    /// <summary>The height as XMP writes EXIF rationals, in centimeters over 100, and whether it is below sea level.</summary>
    public (string Altitude, string Reference)? XmpAltitude
        => Altitude is { } altitude ? ($"{(long)Math.Round(Math.Abs(altitude) * 100)}/100", altitude < 0 ? "1" : "0") : null;

    /// <summary>EXIF's degrees, minutes and seconds, the seconds to a ten-thousandth.</summary>
    public static (uint Numerator, uint Denominator)[] ExifDegrees(double value)
    {
        var total = (long)Math.Round(Math.Abs(value) * 3600 * ExifSecondScale);
        var degrees = total / (3600 * ExifSecondScale);
        var minutes = total % (3600 * ExifSecondScale) / (60 * ExifSecondScale);
        var seconds = total % (60 * ExifSecondScale);
        return [((uint)degrees, 1), ((uint)minutes, 1), ((uint)seconds, (uint)ExifSecondScale)];
    }

    internal static bool TryFromXmp(string? latitude, string? longitude, string? altitude, string? altitudeReference, out GpsText position)
    {
        position = default;
        if (XmpDegrees(latitude, 'S') is not { } north || XmpDegrees(longitude, 'W') is not { } east)
            return false;

        double? height = Rational(altitude) is { } meters ? (altitudeReference?.Trim() == "1" ? -meters : meters) : null;
        return TryParse(string.Create(Invariant, $"{north:R}, {east:R}{(height is { } value ? $", {value:R}" : "")}"), out position);
    }

    internal static bool TryFromExif(
        double[]? latitude,
        string? latitudeReference,
        double[]? longitude,
        string? longitudeReference,
        double[]? altitude,
        byte? altitudeReference,
        out GpsText position)
    {
        position = default;
        if (ExifDegreesValue(latitude, latitudeReference, "S") is not { } north ||
            ExifDegreesValue(longitude, longitudeReference, "W") is not { } east)
            return false;

        double? height = altitude is [var meters] && double.IsFinite(meters)
            ? Math.Abs(meters) * (altitudeReference == 1 || meters < 0 ? -1 : 1)
            : null;
        if (!double.IsFinite(north) || !double.IsFinite(east) || Math.Abs(north) > 90 || Math.Abs(east) > 180)
            return false;

        position = new GpsText(north, east, height);
        return true;
    }

    private static string XmpCoordinate(double value, char positive, char negative)
    {
        var magnitude = Math.Abs(value);
        var degrees = Math.Floor(magnitude);
        var minutes = Math.Round((magnitude - degrees) * 60, 7);
        if (minutes >= 60)
        {
            degrees++;
            minutes = 0;
        }

        return string.Create(Invariant, $"{degrees:0},{minutes:0.0000000}{(value < 0 ? negative : positive)}");
    }

    // "DDD,MM.mmk", "DDD,MM,SSk" or plain degrees.
    private static double? XmpDegrees(string? text, char negative)
    {
        var value = (text ?? "").Trim();
        if (value.Length == 0)
            return null;

        var sign = 1;
        var hemisphere = char.ToUpperInvariant(value[^1]);
        if (hemisphere is 'N' or 'S' or 'E' or 'W')
        {
            sign = hemisphere == negative ? -1 : 1;
            value = value[..^1];
        }

        var parts = value.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length > 3)
            return null;

        var total = 0d;
        for (var i = 0; i < parts.Length; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, Invariant, out var part))
                return null;
            total += part / Math.Pow(60, i);
        }

        return sign * total;
    }

    private static double? Rational(string? text)
    {
        var parts = (text ?? "").Split('/', StringSplitOptions.TrimEntries);
        if (parts.Length is 0 or > 2 || !double.TryParse(parts[0], NumberStyles.Float, Invariant, out var numerator))
            return null;
        if (parts.Length == 1)
            return numerator;
        return double.TryParse(parts[1], NumberStyles.Float, Invariant, out var denominator) && denominator != 0 ? numerator / denominator : null;
    }

    // Degrees, minutes and seconds. A camera that stores them signed can put south or west in the
    // numbers, in the reference letter, or in both.
    private static double? ExifDegreesValue(double[]? parts, string? reference, string negative)
    {
        if (parts is not { Length: >= 1 and <= 3 } || !parts.All(double.IsFinite))
            return null;

        var size = parts.Select((part, i) => Math.Abs(part) / Math.Pow(60, i)).Sum();
        return parts.Any(part => part < 0) || string.Equals(reference?.Trim(), negative, StringComparison.OrdinalIgnoreCase)
            ? -size
            : size;
    }
}
