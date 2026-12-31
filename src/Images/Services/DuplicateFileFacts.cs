using System.IO;
using System.Xml;
using System.Xml.Linq;
using ImageMagick;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// The rating, the keywords and the names of every other field found in a photo or its sidecar.
/// Keywords are kept per XMP property, so a hierarchy goes back where it came from.
/// </summary>
public sealed record DuplicateMetadata(
    int? Rating,
    IReadOnlyDictionary<XName, IReadOnlyList<string>> Keywords,
    IReadOnlySet<string> Fields,
    bool IsReadable = true)
{
    public static DuplicateMetadata Empty { get; } =
        new(null, new Dictionary<XName, IReadOnlyList<string>>(), new HashSet<string>());

    public static DuplicateMetadata Unreadable { get; } = Empty with { IsReadable = false };

    /// <summary>What applies to a photo: its sidecar's rating before its own, and everything else from both.</summary>
    public static DuplicateMetadata Combine(DuplicateMetadata embedded, DuplicateMetadata sidecar)
        => new(
            sidecar.Rating ?? embedded.Rating,
            embedded.Keywords.Concat(sidecar.Keywords)
                .GroupBy(list => list.Key)
                .ToDictionary(
                    group => group.Key,
                    group => (IReadOnlyList<string>)group.SelectMany(list => list.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()),
            embedded.Fields.Concat(sidecar.Fields).ToHashSet(StringComparer.Ordinal),
            embedded.IsReadable && sidecar.IsReadable);
}

/// <summary>What the keep rules and the metadata check need to know about a file itself, without its sidecar.</summary>
public sealed record DuplicateFileFacts(
    long? PixelCount,
    DateTime? CapturedAt,
    string? ColorProfile,
    DuplicateMetadata Metadata)
{
    public static DuplicateFileFacts Unknown { get; } = new(null, null, null, DuplicateMetadata.Unreadable);
}

// Preserve the three distinct XMP keyword lists without accepting arbitrary XML names from
// a decoder. A missing list is different from a list present with no keywords.
internal sealed record DuplicateHeader(long Pixels, DateTime? Captured, string? Profile, int? Rating,
    string[]?[] Keywords, string[] Fields, bool Readable)
{
    public bool IsValid => Pixels >= 0 && Keywords.Length == DuplicateFileFactsReader.KeywordLists.Count &&
        Keywords.All(list => list is null || Array.TrueForAll(list, word => word is not null)) &&
        Array.TrueForAll(Fields, name => name is not null);

    public DuplicateFileFacts ToFacts()
    {
        var lists = new Dictionary<XName, IReadOnlyList<string>>();
        for (var i = 0; i < Keywords.Length; i++)
        {
            if (Keywords[i] is { } values)
                lists[DuplicateFileFactsReader.KeywordLists[i]] = values;
        }
        return new DuplicateFileFacts(Pixels, Captured, Profile,
            new DuplicateMetadata(Rating, lists, Fields.ToHashSet(StringComparer.Ordinal), Readable));
    }
}

internal static class DuplicateFileFactsReader
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(DuplicateFileFactsReader));

    private static readonly XNamespace NsRdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace NsXmp = "http://ns.adobe.com/xap/1.0/";
    private static readonly XNamespace NsMediaManagement = "http://ns.adobe.com/xap/1.0/mm/";
    private static readonly XNamespace NsDc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace NsPhotoshop = "http://ns.adobe.com/photoshop/1.0/";
    private static readonly XNamespace NsExif = "http://ns.adobe.com/exif/1.0/";
    private static readonly XNamespace NsExifEx = "http://cipa.jp/exif/1.0/";
    private static readonly XNamespace NsTiff = "http://ns.adobe.com/tiff/1.0/";

    internal static readonly XName FlatKeywords = NsDc + "subject";

    /// <summary>The XMP lists that hold keywords: plain ones, Lightroom's hierarchy and digiKam's.</summary>
    internal static readonly IReadOnlyList<XName> KeywordLists =
    [
        FlatKeywords,
        XName.Get("hierarchicalSubject", "http://ns.adobe.com/lightroom/1.0/"),
        XName.Get("TagsList", "http://www.digikam.org/ns/1.0/"),
    ];

    // These describe how the file is stored or which program saved it last. Every copy has its own.
    private static readonly HashSet<string> StorageFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "ImageWidth", "ImageLength", "BitsPerSample", "Compression", "PhotometricInterpretation", "Orientation",
        "SamplesPerPixel", "RowsPerStrip", "StripOffsets", "StripByteCounts", "StripRowCounts", "PlanarConfiguration",
        "TileWidth", "TileLength", "TileOffsets", "TileByteCounts", "Predictor", "SampleFormat", "ExtraSamples", "FillOrder",
        "XResolution", "YResolution", "ResolutionUnit", "YCbCrCoefficients", "YCbCrSubsampling", "YCbCrPositioning",
        "ReferenceBlackWhite", "WhitePoint", "PrimaryChromaticities", "TransferFunction", "PageNumber", "NewSubfileType", "SubfileType",
        "JPEGInterchangeFormat", "JPEGInterchangeFormatLength", "PixelXDimension", "PixelYDimension", "ColorSpace",
        "ComponentsConfiguration", "CompressedBitsPerPixel", "ExifVersion", "FlashpixVersion", "NativeDigest",
        "SubIFDOffset", "GPSIFDOffset", "InteroperabilityIFDOffset", "SubIFDs", "InteroperabilityIndex", "InteroperabilityVersion", "GPSVersionID",
        "DateTime", "OffsetTime", "SubsecTime", "Software", "ProcessingSoftware", "Rating", "RatingPercent",
    };

    private static readonly HashSet<XName> XmpBookkeeping =
    [
        NsXmp + "ModifyDate", NsXmp + "MetadataDate", NsXmp + "CreatorTool", NsDc + "format",
        NsPhotoshop + "SidecarForExtension", NsPhotoshop + "ColorMode", NsPhotoshop + "ICCProfile", NsPhotoshop + "LegacyIPTCDigest",
    ];

    /// <summary>Reads the header only. A document or archive is never opened, the same as in the scan.</summary>
    public static DuplicateFileFacts Read(string path)
        => ViewDecoder.ReadBatch([new BrowseFile(path, BrowseRead.Duplicate)])[0].Duplicate?.ToFacts() ?? DuplicateFileFacts.Unknown;

    internal static DuplicateHeader Extract(MagickImage image)
    {
        var exif = image.GetExifProfile();
        var metadata = ReadEmbedded(image, exif);
        return new DuplicateHeader(
            (long)image.Width * image.Height,
            MetadataDate.TryFromExif(exif?.GetValue(ExifTag.DateTimeOriginal)?.Value, offsetTimeOriginal: null).Value?.DateTime,
            image.GetColorProfile() is { } profile ? profile.Description ?? "ICC" : null,
            metadata.Rating, KeywordLists.Select(name => metadata.Keywords.GetValueOrDefault(name)?.ToArray()).ToArray(),
            metadata.Fields.ToArray(), metadata.IsReadable);
    }

    public static DuplicateMetadata ReadSidecars(string path)
    {
        var metadata = DuplicateMetadata.Empty;
        foreach (var sidecarPath in FindSidecars(path))
        {
            try
            {
                metadata = DuplicateMetadata.Combine(ReadXmp(BoundedXmlReader.Load(sidecarPath)), metadata);
            }
            catch (Exception ex) when (IsUnreadable(ex))
            {
                Log.LogWarning(ex, "Could not read the sidecar {Path}", sidecarPath);
                return DuplicateMetadata.Unreadable;
            }
        }

        return metadata;
    }

    /// <summary>The sidecars of a photo that exist, the one that wins first.</summary>
    internal static IEnumerable<string> FindSidecars(string path)
    {
        if (File.Exists(path + ".xmp"))
            yield return path + ".xmp";
        if (SidecarCompanionFiles.FindStemSidecar(path) is { } stemSidecar)
            yield return stemSidecar;
    }

    private static DuplicateMetadata ReadEmbedded(MagickImage image, IExifProfile? exif)
    {
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in exif?.Values ?? [])
        {
            if (!string.IsNullOrWhiteSpace(value.ToString()))
                AddField(fields, value.Tag.ToString()!);
        }

        var keywords = new List<string>();
        foreach (var value in image.GetIptcProfile()?.Values ?? [])
        {
            if (value.Tag == IptcTag.Keyword)
                keywords.Add(value.Value);
            else if (value.Tag == IptcTag.CreatedDate)
                AddField(fields, "DateTimeOriginal");
            else if (value.Tag is not (IptcTag.RecordVersion or IptcTag.CreatedTime or IptcTag.OriginatingProgram or IptcTag.ProgramVersion))
                fields.Add("IPTC " + value.Tag);
        }

        foreach (var name in image.ProfileNames)
        {
            // Photoshop's block repeats the IPTC data, and the other "app" segments are encoder notes.
            // Segment 11 holds Content Credentials.
            if (name is "exif" or "xmp" or "iptc" or "icc" or "icm" or "8bim" ||
                (name.StartsWith("app", StringComparison.OrdinalIgnoreCase) && name != "app11"))
                continue;
            fields.Add(name);
        }

        fields.UnionWith(MetadataEditService.FindStoredText(image));
        var embedded = new DuplicateMetadata(
            exif?.GetValue(ExifTag.Rating)?.Value is { } rating and > 0 ? Math.Min((int)rating, 5) : null,
            keywords.Count == 0
                ? DuplicateMetadata.Empty.Keywords
                : new Dictionary<XName, IReadOnlyList<string>> { [FlatKeywords] = keywords },
            fields);

        if (image.GetProfile("xmp")?.ToByteArray() is not { } packet)
            return embedded;

        try
        {
            using var stream = new MemoryStream(packet, 0, packet.AsSpan().TrimEnd((byte)0).Length);
            return DuplicateMetadata.Combine(embedded, ReadXmp(BoundedXmlReader.Load(stream)));
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException)
        {
            return embedded with { IsReadable = false };
        }
    }

    private static DuplicateMetadata ReadXmp(XDocument document)
    {
        var fields = new HashSet<string>(StringComparer.Ordinal);
        var keywords = new Dictionary<XName, IReadOnlyList<string>>();
        foreach (var description in document.Descendants(NsRdf + "RDF").Elements(NsRdf + "Description"))
        {
            foreach (var attribute in description.Attributes())
            {
                if (!attribute.IsNamespaceDeclaration &&
                    attribute.Name.Namespace != NsRdf &&
                    attribute.Name.Namespace != XNamespace.Xml &&
                    !string.IsNullOrWhiteSpace(attribute.Value))
                    AddXmpField(fields, attribute.Name);
            }

            foreach (var property in description.Elements())
            {
                if (KeywordLists.Contains(property.Name))
                {
                    keywords[property.Name] = property.Descendants(NsRdf + "li")
                        .Select(item => item.Value.Trim())
                        .Where(value => value.Length > 0)
                        .ToArray();
                }
                else if (!string.IsNullOrWhiteSpace(property.Value) || property.DescendantsAndSelf().Any(element => element.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration)))
                {
                    AddXmpField(fields, property.Name);
                }
            }
        }

        return new DuplicateMetadata(XmpRating.Read(document, minRating: -1), keywords, fields);
    }

    private static void AddXmpField(HashSet<string> fields, XName name)
    {
        if (name.Namespace == NsMediaManagement ||
            XmpBookkeeping.Contains(name) ||
            name.LocalName.Equals("Rating", StringComparison.OrdinalIgnoreCase))
            return;

        // The same facts have the same names in EXIF, so a copy that has them there isn't missing them.
        if (name.Namespace == NsExif || name.Namespace == NsExifEx || name.Namespace == NsTiff)
            AddField(fields, name.LocalName);
        else if (name == NsPhotoshop + "DateCreated")
            AddField(fields, "DateTimeOriginal");
        else if (name == NsXmp + "CreateDate")
            AddField(fields, "DateTimeDigitized");
        else
            fields.Add(name.ToString());
    }

    private static void AddField(HashSet<string> fields, string name)
    {
        if (!StorageFields.Contains(name))
            fields.Add(name);
    }

    private static bool IsUnreadable(Exception ex)
        => ex is MagickException or IOException or UnauthorizedAccessException or System.Security.SecurityException
            or XmlException or InvalidDataException or InvalidOperationException or NotSupportedException or ArgumentException;
}
