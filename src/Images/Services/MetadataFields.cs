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
    CaptureDate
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
    Date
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
        new(MetadataField.CaptureDate, Exif + "DateTimeOriginal", XmpValueKind.Date, IptcDataSet: 55, InTemplate: false, Copy: Photoshop + "DateCreated")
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
        MetadataField.CaptureDate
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
        _ => field.ToString()
    };

    /// <summary>A line shown under the field on how to fill it in, or empty.</summary>
    public static string Hint(MetadataField field) => field switch
    {
        MetadataField.Creator => Strings.MetadataFieldCreatorHint,
        MetadataField.Keywords => Strings.MetadataFieldKeywordsHint,
        MetadataField.CaptureDate => Strings.MetadataFieldCaptureDateHint,
        _ => ""
    };

    /// <summary>False for text the field can't hold, such as a date that isn't one. Empty is always valid.</summary>
    public static bool IsValid(MetadataField field, string? value)
        => Info(field).Kind != XmpValueKind.Date || string.IsNullOrWhiteSpace(value) || CaptureDateText.TryParse(value, out _);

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
