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
    ContactCountry
}

/// <summary>How a field is kept in XMP.</summary>
internal enum XmpValueKind
{
    Text,
    LanguageAlternative,
    OrderedList,
    Boolean,
    ContactInfo
}

/// <summary>Where a field lives: its XMP property and, for the fields IPTC has, its dataset in record 2.</summary>
internal sealed record MetadataFieldInfo(MetadataField Field, XName XmpName, XmpValueKind Kind, byte IptcDataSet = 0)
{
    public string Label => MetadataFields.Label(Field);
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

    /// <summary>Several creators are written as one list, separated like this.</summary>
    internal const char ListSeparator = ';';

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
        new(MetadataField.ContactCountry, IptcCore + "CiAdrCtry", XmpValueKind.ContactInfo)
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
        _ => field.ToString()
    };

    /// <summary>Trims the value and puts it in the one form it is stored and compared in.</summary>
    public static string Normalize(MetadataField field, string? value)
    {
        var text = (value ?? "").Trim();
        return Info(field).Kind switch
        {
            XmpValueKind.OrderedList => JoinList(SplitList(text)),
            XmpValueKind.Boolean => NormalizeBoolean(text),
            _ => text
        };
    }

    internal static IReadOnlyList<string> SplitList(string? value)
        => (value ?? "")
            .Split(ListSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

    internal static string JoinList(IEnumerable<string> items)
        => string.Join(ListSeparator + " ", items.Select(item => item.Trim()).Where(item => item.Length > 0));

    private static string NormalizeBoolean(string text)
        => text.Equals("true", StringComparison.OrdinalIgnoreCase) ? Copyrighted
            : text.Equals("false", StringComparison.OrdinalIgnoreCase) ? PublicDomain
            : "";
}
