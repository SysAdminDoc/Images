using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

/// <summary>What the photo says about itself, in the words of whoever described it.</summary>
/// <param name="AltText">A short description written for people who can't see the photo.</param>
/// <param name="ExtendedDescription">The longer version of the same.</param>
public sealed record PhotoDescription(string? AltText, string? ExtendedDescription, string? Title)
{
    public static PhotoDescription Empty { get; } = new(null, null, null);
}

/// <summary>
/// Reads the descriptive fields of the IPTC Photo Metadata Standard from the data inside an image.
/// </summary>
internal static class PhotoDescriptionReader
{
    // Alt text should stay under 250 characters and nothing limits the long description, but the
    // values come from files anyone can write.
    private const int MaxLength = 10_000;

    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace IptcCore = "http://iptc.org/std/Iptc4xmpCore/1.0/xmlns/";
    private static readonly XNamespace DublinCore = "http://purl.org/dc/elements/1.1/";

    internal static PhotoDescription Read(IMagickImage image)
    {
        var descriptions = ReadXmpDescriptions(image.GetProfile("xmp")?.ToByteArray());
        return new PhotoDescription(
            ReadText(descriptions, IptcCore + "AltTextAccessibility"),
            ReadText(descriptions, IptcCore + "ExtDescrAccessibility"),
            ReadText(descriptions, DublinCore + "title") ?? ReadIptcTitle(image));
    }

    // Only the picture's own description. Deeper ones describe the files it was made from.
    private static IReadOnlyList<XElement> ReadXmpDescriptions(byte[]? packet)
    {
        if (packet is null)
            return [];

        try
        {
            using var stream = new MemoryStream(packet, 0, packet.AsSpan().TrimEnd((byte)0).Length);
            return BoundedXmlReader.Load(stream).Descendants(Rdf + "RDF").Elements().ToList();
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException)
        {
            return [];
        }
    }

    private static string? ReadText(IReadOnlyList<XElement> descriptions, XName name)
        => descriptions.Elements(name).Select(ReadLanguageAlternative)
            .Concat(descriptions.Attributes(name).Select(attribute => Clean(attribute.Value)))
            .FirstOrDefault(text => text is not null);

    /// <summary>Picks the reader's language, then the default the author marked, then whatever is there.</summary>
    private static string? ReadLanguageAlternative(XElement property)
    {
        if (!property.HasElements)
            return Clean(property.Value);

        var culture = Strings.Culture ?? CultureInfo.CurrentUICulture;
        return property.Descendants(Rdf + "li")
            .Select(item => (Text: Clean(item.Value), Rank: RankLanguage(item.Attribute(XNamespace.Xml + "lang")?.Value, culture)))
            .Where(item => item.Text is not null)
            .OrderBy(item => item.Rank)
            .FirstOrDefault().Text;
    }

    private static int RankLanguage(string? tag, CultureInfo culture)
    {
        if (string.Equals(tag, culture.Name, StringComparison.OrdinalIgnoreCase))
            return 0;
        if (string.Equals(tag?.Split('-')[0], culture.TwoLetterISOLanguageName, StringComparison.OrdinalIgnoreCase))
            return 1;
        return string.Equals(tag, "x-default", StringComparison.OrdinalIgnoreCase) ? 2 : 3;
    }

    // Photos from before XMP keep their title here. One in an old code page can't be read back.
    private static string? ReadIptcTitle(IMagickImage image)
        => image.GetIptcProfile()?.GetValue(IptcTag.Title)?.Value is { } title && !title.Contains('\uFFFD')
            ? Clean(title)
            : null;

    private static string? Clean(string? value)
        => ImageMetadataService.Clean(value) is { } text
            ? text[..Math.Min(text.Length, MaxLength)]
            : null;
}
