using System.Globalization;
using System.IO;
using System.Xml.Linq;

namespace Images.Tests;

/// <summary>What a test reads back from an image's .xmp sidecar.</summary>
internal sealed record XmpSidecarContent(int? Rating, string[] FlatKeywords, string[] HierarchicalKeywords);

/// <summary>
/// Reads a sidecar independently of the app's own XMP code, so a test can check what was written.
/// Keywords come back trimmed, without repeats and in case-insensitive order.
/// </summary>
internal static class XmpSidecarTestReader
{
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Lr = "http://ns.adobe.com/lightroom/1.0/";
    private static readonly XNamespace DigiKam = "http://www.digikam.org/ns/1.0/";
    private static readonly XNamespace Xmp = "http://ns.adobe.com/xap/1.0/";

    public static XmpSidecarContent Read(string imagePath)
    {
        var document = XDocument.Load(imagePath + ".xmp");
        var rating = document.Descendants(Rdf + "Description").Attributes(Xmp + "Rating").Select(value => value.Value)
            .Concat(document.Descendants(Xmp + "Rating").Select(value => value.Value))
            .FirstOrDefault();
        return new XmpSidecarContent(
            rating is null ? null : int.Parse(rating, CultureInfo.InvariantCulture),
            Items(document, Dc + "subject"),
            Items(document, Lr + "hierarchicalSubject", DigiKam + "TagsList"));
    }

    private static string[] Items(XDocument document, params XName[] names)
        => names
            .SelectMany(name => document.Descendants(name))
            .SelectMany(list => list.Descendants(Rdf + "li"))
            .Select(item => item.Value.Trim())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
