using System.Globalization;
using System.IO;
using System.Security;
using System.Xml;
using System.Xml.Linq;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public enum PhotoPick
{
    None,
    Picked,
    Rejected
}

/// <summary>A photo's culling marks: a 0 to 5 star rating, a color label, and pick or reject.</summary>
public sealed record PhotoFlags(int Rating, string? Label, PhotoPick Pick)
{
    public static PhotoFlags Empty { get; } = new(0, null, PhotoPick.None);
}

/// <summary>
/// Reads and writes culling marks in the XMP sidecar other tools share. The rating is
/// <c>xmp:Rating</c> and a reject is <c>xmp:Rating="-1"</c>, as Lightroom, Bridge and darktable
/// write it. The color label is <c>xmp:Label</c>. XMP has no standard pick flag, so a pick goes in
/// digiKam's <c>digiKam:PickLabel</c> (3 accepted, 1 rejected), the one other tools read.
/// </summary>
internal static class PhotoFlagSidecar
{
    internal static readonly XNamespace X = "adobe:ns:meta/";
    internal static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    internal static readonly XNamespace Xmp = "http://ns.adobe.com/xap/1.0/";
    internal static readonly XNamespace DigiKam = "http://www.digikam.org/ns/1.0/";

    private const int PickLabelRejected = 1;
    private const int PickLabelAccepted = 3;

    public static readonly IReadOnlyList<string> Labels = ["Red", "Yellow", "Green", "Blue", "Purple"];

    /// <summary>The sidecar the catalog reads first: <c>photo.jpg.xmp</c>, then <c>photo.xmp</c>; a new one is <c>photo.jpg.xmp</c>.</summary>
    public static string SidecarPathFor(string imagePath)
    {
        var full = imagePath + ".xmp";
        if (File.Exists(full))
            return full;

        var directory = Path.GetDirectoryName(imagePath);
        var basename = Path.GetFileNameWithoutExtension(imagePath);
        if (!string.IsNullOrWhiteSpace(directory) && !string.IsNullOrWhiteSpace(basename))
        {
            var shared = Path.Combine(directory, basename + ".xmp");
            if (File.Exists(shared))
                return shared;
        }

        return full;
    }

    public static bool TryNormalizeLabel(string? value, out string? label)
    {
        label = null;
        if (string.IsNullOrWhiteSpace(value) || value.Equals("None", StringComparison.OrdinalIgnoreCase))
            return true;

        label = Labels.FirstOrDefault(known => known.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase));
        return label is not null;
    }

    public static PhotoFlags Read(string imagePath)
    {
        var sidecarPath = SidecarPathFor(imagePath);
        return File.Exists(sidecarPath)
            ? Read(BoundedXmlReader.Load(sidecarPath, LoadOptions.None))
            : PhotoFlags.Empty;
    }

    internal static PhotoFlags Read(XDocument document)
    {
        var rating = XmpRating.Read(document, minRating: -1) ?? 0;
        var pickLabel = ReadInt(document, DigiKam + "PickLabel");
        var pick = rating < 0 || pickLabel == PickLabelRejected
            ? PhotoPick.Rejected
            : pickLabel == PickLabelAccepted ? PhotoPick.Picked : PhotoPick.None;
        TryNormalizeLabel(ReadValue(document, Xmp + "Label"), out var label);
        return new PhotoFlags(pick == PhotoPick.Rejected ? 0 : Math.Clamp(rating, 0, 5), label, pick);
    }

    public static PhotoFlags Update(string imagePath, Func<PhotoFlags, PhotoFlags> change)
        => UpdateSidecar(SidecarPathFor(imagePath), change);

    /// <summary>Writes an import rating (-1 is a reject) to an exact sidecar path.</summary>
    public static void WriteRating(string sidecarPath, int rating)
        => UpdateSidecar(sidecarPath, flags => rating < 0
            ? flags with { Rating = 0, Pick = PhotoPick.Rejected }
            : flags with { Rating = Math.Clamp(rating, 0, 5), Pick = flags.Pick == PhotoPick.Rejected ? PhotoPick.None : flags.Pick });

    private static PhotoFlags UpdateSidecar(string sidecarPath, Func<PhotoFlags, PhotoFlags> change)
    {
        var document = File.Exists(sidecarPath)
            ? BoundedXmlReader.Load(sidecarPath, LoadOptions.None)
            : NewDocument();
        var flags = Normalize(change(Read(document)));
        var description = FindOrAddDescription(document);

        XmpRating.RemoveAll(document);
        RemoveAll(document, Xmp + "Label");
        RemoveAll(document, DigiKam + "PickLabel");

        EnsurePrefix(description, "xmp", Xmp);
        var rating = flags.Pick == PhotoPick.Rejected ? -1 : flags.Rating;
        description.SetAttributeValue(Xmp + "Rating", rating.ToString(CultureInfo.InvariantCulture));
        if (flags.Label is not null)
            description.SetAttributeValue(Xmp + "Label", flags.Label);
        if (flags.Pick != PhotoPick.None)
        {
            EnsurePrefix(description, "digiKam", DigiKam);
            var pickLabel = flags.Pick == PhotoPick.Picked ? PickLabelAccepted : PickLabelRejected;
            description.SetAttributeValue(DigiKam + "PickLabel", pickLabel.ToString(CultureInfo.InvariantCulture));
        }

        SidecarWriter.SaveAtomically(document, sidecarPath);
        return flags;
    }

    private static PhotoFlags Normalize(PhotoFlags flags)
    {
        TryNormalizeLabel(flags.Label, out var label);
        return flags.Pick == PhotoPick.Rejected
            ? new PhotoFlags(0, label, PhotoPick.Rejected)
            : new PhotoFlags(Math.Clamp(flags.Rating, 0, 5), label, flags.Pick);
    }

    private static XDocument NewDocument()
        => new(
            new XElement(
                X + "xmpmeta",
                new XAttribute(XNamespace.Xmlns + "x", X.NamespaceName),
                new XElement(
                    Rdf + "RDF",
                    new XAttribute(XNamespace.Xmlns + "rdf", Rdf.NamespaceName),
                    new XElement(Rdf + "Description", new XAttribute(XNamespace.Xmlns + "xmp", Xmp.NamespaceName)))));

    private static XElement FindOrAddDescription(XDocument document)
    {
        var rdfRoot = document.Descendants().FirstOrDefault(
            element => element.Name.LocalName.Equals("RDF", StringComparison.OrdinalIgnoreCase));
        if (rdfRoot is null)
        {
            rdfRoot = new XElement(Rdf + "RDF", new XAttribute(XNamespace.Xmlns + "rdf", Rdf.NamespaceName));
            if (document.Root is null)
                document.Add(new XElement(X + "xmpmeta", new XAttribute(XNamespace.Xmlns + "x", X.NamespaceName), rdfRoot));
            else
                document.Root.Add(rdfRoot);
        }

        var description = rdfRoot.Elements().FirstOrDefault(
            element => element.Name.LocalName.Equals("Description", StringComparison.OrdinalIgnoreCase));
        if (description is null)
        {
            description = new XElement(Rdf + "Description");
            rdfRoot.Add(description);
        }

        return description;
    }

    private static void EnsurePrefix(XElement element, string prefix, XNamespace ns)
    {
        if (element.GetPrefixOfNamespace(ns) is null)
            element.SetAttributeValue(XNamespace.Xmlns + prefix, ns.NamespaceName);
    }

    private static void RemoveAll(XDocument document, XName name)
    {
        foreach (var attribute in document.Descendants().Attributes(name).ToArray())
            attribute.Remove();
        foreach (var element in document.Descendants(name).Where(element => !element.HasElements).ToArray())
            element.Remove();
    }

    private static string? ReadValue(XDocument document, XName name)
        => document.Descendants().Attributes(name).Select(attribute => attribute.Value).FirstOrDefault()
           ?? document.Descendants(name).Where(element => !element.HasElements).Select(element => element.Value).FirstOrDefault();

    private static int? ReadInt(XDocument document, XName name)
        => int.TryParse(ReadValue(document, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
}

/// <summary>How culling marks read on screen: stars, then pick or rejected, then the label.</summary>
internal static class PhotoFlagText
{
    private const char Star = (char)0x2605;
    private const string Separator = " \u00B7 ";

    public static string LabelName(string label) => label switch
    {
        "Red" => Strings.PhotoLabelRed,
        "Yellow" => Strings.PhotoLabelYellow,
        "Green" => Strings.PhotoLabelGreen,
        "Blue" => Strings.PhotoLabelBlue,
        "Purple" => Strings.PhotoLabelPurple,
        _ => label
    };

    public static string Stars(int count) => new(Star, Math.Clamp(count, 0, 5));

    public static string Summary(PhotoFlags flags)
    {
        var parts = new List<string>(3);
        if (flags.Pick == PhotoPick.Rejected)
        {
            parts.Add(Strings.PhotoFlagRejected);
        }
        else
        {
            if (flags.Rating > 0)
                parts.Add(Stars(flags.Rating));
            if (flags.Pick == PhotoPick.Picked)
                parts.Add(Strings.PhotoFlagPicked);
        }

        if (flags.Label is not null)
            parts.Add(LabelName(flags.Label));
        return string.Join(Separator, parts);
    }
}

/// <summary>Writes culling marks and refreshes that one photo in the catalog, with no rescan.</summary>
public sealed class PhotoFlagService
{
    private static readonly ILogger Log = Images.Services.Log.For<PhotoFlagService>();

    private readonly Lazy<CatalogService?> _catalog;

    public PhotoFlagService()
        : this(OpenExistingCatalog)
    {
    }

    internal PhotoFlagService(Func<CatalogService?> catalog)
    {
        _catalog = new Lazy<CatalogService?>(catalog);
    }

    public PhotoFlags Read(string imagePath)
    {
        try
        {
            return PhotoFlagSidecar.Read(imagePath);
        }
        catch (Exception ex) when (IsSidecarFailure(ex))
        {
            Log.LogDebug(ex, "Could not read culling marks for {Path}", imagePath);
            return PhotoFlags.Empty;
        }
    }

    public PhotoFlags SetRating(string imagePath, int rating)
        => Apply(imagePath, flags => flags with
        {
            Rating = Math.Clamp(rating, 0, 5),
            Pick = flags.Pick == PhotoPick.Rejected ? PhotoPick.None : flags.Pick
        });

    public PhotoFlags SetLabel(string imagePath, string? label)
        => Apply(imagePath, flags => flags with { Label = label });

    public PhotoFlags TogglePick(string imagePath)
        => Apply(imagePath, flags => flags with { Pick = flags.Pick == PhotoPick.Picked ? PhotoPick.None : PhotoPick.Picked });

    public PhotoFlags ToggleReject(string imagePath)
        => Apply(imagePath, flags => flags with { Pick = flags.Pick == PhotoPick.Rejected ? PhotoPick.None : PhotoPick.Rejected });

    /// <summary>Throws IOException, UnauthorizedAccessException or InvalidDataException when the sidecar can't be written.</summary>
    private PhotoFlags Apply(string imagePath, Func<PhotoFlags, PhotoFlags> change)
    {
        PhotoFlags flags;
        try
        {
            flags = PhotoFlagSidecar.Update(imagePath, change);
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException or SecurityException)
        {
            throw new InvalidDataException(ex.Message, ex);
        }

        try
        {
            _catalog.Value?.RefreshSidecar(imagePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.LogWarning(ex, "Catalog was not refreshed after a culling mark on {Path}", imagePath);
        }

        return flags;
    }

    internal static bool IsSidecarFailure(Exception ex)
        => ex is IOException or UnauthorizedAccessException or InvalidDataException or XmlException or
            InvalidOperationException or SecurityException;

    // A rating never creates a catalog; it only updates one that's already there.
    private static CatalogService? OpenExistingCatalog()
    {
        var path = CatalogService.DefaultCatalogPath;
        return path is not null && File.Exists(path) ? new CatalogService(path) : null;
    }
}
