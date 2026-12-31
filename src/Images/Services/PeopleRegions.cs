using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using ImageMagick;

namespace Images.Services;

/// <summary>
/// A person named on a picture. The box is in 0 to 1 fractions of the picture as it is stored,
/// before its orientation tag is applied, and is empty when the name came without one.
/// </summary>
public sealed record PeopleRegion(string Name, double Left, double Top, double Width, double Height)
{
    public bool HasBox => Width > 0 && Height > 0;

    public double CenterX => Left + Width / 2;

    public double CenterY => Top + Height / 2;

    public bool Contains(double x, double y) =>
        HasBox && x >= Left && x <= Left + Width && y >= Top && y <= Top + Height;
}

/// <summary>The people named on one file, with the size people see it at.</summary>
public sealed record PeopleOnFile(
    IReadOnlyList<PeopleRegion> Regions,
    Orientation Orientation,
    int UprightWidth,
    int UprightHeight);

/// <summary>
/// Reads the people other programs named on a picture: Metadata Working Group face regions
/// (Lightroom, digiKam, Picasa and Images write these) and Windows Live Photo Gallery's
/// <c>MP:RegionInfo</c>. Nothing is written back to the file.
/// </summary>
public static class PeopleRegions
{
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace MwgRs = "http://www.metadataworkinggroup.com/schemas/regions/";
    private static readonly XNamespace StArea = "http://ns.adobe.com/xmp/sType/Area#";
    private static readonly XNamespace Mp = "http://ns.microsoft.com/photo/1.2/";
    private static readonly XNamespace MpRi = "http://ns.microsoft.com/photo/1.2/t/RegionInfo#";
    private static readonly XNamespace MpReg = "http://ns.microsoft.com/photo/1.2/t/Region#";

    /// <summary>
    /// The named people in <paramref name="document"/>, their boxes in the Metadata Working Group
    /// convention whatever program wrote them. <paramref name="orientation"/> is the picture's own,
    /// which decides how a Microsoft rectangle is read (see <see cref="MicrosoftOrientation"/>).
    /// </summary>
    public static IReadOnlyList<PeopleRegion> Read(XDocument document, Orientation orientation = Orientation.Undefined)
    {
        ArgumentNullException.ThrowIfNull(document);
        var regions = new List<PeopleRegion>();
        var turned = MicrosoftOrientation((int)orientation, HasNamedMwgFaces(document)) != (int)orientation;
        foreach (var info in document.Descendants(Mp + "RegionInfo"))
        {
            var root = info.Element(Rdf + "Description") ?? info;
            foreach (var item in root.Element(MpRi + "Regions")?.Element(Rdf + "Bag")?.Elements(Rdf + "li") ?? [])
            {
                var region = item.Element(Rdf + "Description") ?? item;
                if (Field(region, MpReg + "PersonDisplayName") is not { } name)
                    continue;

                var parts = Field(region, MpReg + "Rectangle")?.Split(',');
                var person = parts is { Length: 4 } &&
                             TryNumber(parts[0], out var x) && TryNumber(parts[1], out var y) &&
                             TryNumber(parts[2], out var w) && TryNumber(parts[3], out var h)
                    ? turned
                        ? new PeopleRegion(name, 1 - x - w, 1 - y - h, w, h)
                        : new PeopleRegion(name, x, y, w, h)
                    : new PeopleRegion(name, 0, 0, 0, 0);
                if (!CoversWholePicture(person))
                    regions.Add(person);
            }
        }

        foreach (var list in document.Descendants(MwgRs + "RegionList"))
        {
            foreach (var item in list.Elements().Elements(Rdf + "li"))
            {
                if (NamedMwgFace(item) is { } face)
                    regions.Add(face);
            }
        }

        return regions;
    }

    /// <summary>
    /// The orientation whose turn puts a Microsoft Photo rectangle upright. Windows Photo Gallery
    /// and other Microsoft apps store <c>MP:RegionInfo</c> rectangles turned 180 degrees from the
    /// Metadata Working Group convention on orientations 6 and 8, so they take the opposite turn;
    /// every other orientation is its own inverse (PhotoPrism #5994). digiKam writes both kinds the
    /// same way, so rectangles beside named MWG faces keep the MWG turn until a rotated digiKam file
    /// shows otherwise.
    /// </summary>
    internal static int MicrosoftOrientation(int orientation, bool besideMwgFaces) => besideMwgFaces
        ? orientation
        : orientation switch
        {
            6 => 8,
            8 => 6,
            _ => orientation,
        };

    /// <summary>Whether <paramref name="scope"/> names anyone in a Metadata Working Group face region.</summary>
    internal static bool HasNamedMwgFaces(XContainer scope)
        => scope.Descendants(MwgRs + "RegionList").Elements().Elements(Rdf + "li").Any(item => NamedMwgFace(item) is not null);

    // The named person in an MWG region that is a face or has no type (with an empty box when it has
    // none), or null.
    private static PeopleRegion? NamedMwgFace(XElement item)
    {
        var region = item.Element(Rdf + "Description") ?? item;
        if (Field(region, MwgRs + "Type") is { } type && !type.Equals("Face", StringComparison.OrdinalIgnoreCase))
            return null;
        if (Field(region, MwgRs + "Name") is not { } name)
            return null;

        var area = region.Element(MwgRs + "Area");
        var areaRoot = area?.Element(Rdf + "Description") ?? area;
        var unit = areaRoot is null ? null : Field(areaRoot, StArea + "unit");
        var face = areaRoot is not null &&
                   (unit is null || unit.Equals("normalized", StringComparison.OrdinalIgnoreCase)) &&
                   TryNumber(Field(areaRoot, StArea + "x"), out var x) &&
                   TryNumber(Field(areaRoot, StArea + "y"), out var y) &&
                   TryNumber(Field(areaRoot, StArea + "w"), out var w) &&
                   TryNumber(Field(areaRoot, StArea + "h"), out var h)
            ? new PeopleRegion(name, x - w / 2, y - h / 2, w, h)
            : new PeopleRegion(name, 0, 0, 0, 0);
        return CoversWholePicture(face) ? null : face;
    }

    // Microsoft camera apps save the whole frame as a region: nameless on Windows Phone, and named
    // (such as "LumiaOriginalROI") on Lumia phones. It marks the picture, not a face, so neither kind
    // is offered as one, nor counts as a named face beside Microsoft rectangles.
    private static bool CoversWholePicture(PeopleRegion region) => region.Width >= 0.99 && region.Height >= 0.99;

    /// <summary>The people in the picture's own XMP packet.</summary>
    public static IReadOnlyList<PeopleRegion> FromProfile(IMagickImage<float>? image)
    {
        if (image?.GetProfile("xmp")?.ToByteArray() is not { Length: > 0 } packet)
            return [];

        try
        {
            using var stream = new MemoryStream(packet, writable: false);
            return Read(BoundedXmlReader.Load(stream), image.Orientation);
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>The people in the picture's own XMP and in its sidecar.</summary>
    public static PeopleOnFile ReadFile(string path)
    {
        var facts = ViewDecoder.ReadBatch([new BrowseFile(path, BrowseRead.People)])[0];
        if (facts.Header is not { } header)
            return new PeopleOnFile([], Orientation.Undefined, 0, 0);
        var regions = new List<PeopleRegion>(facts.People ?? []);
        // The lookup every sidecar write uses, so a JPEG never takes the faces in its RAW twin's photo.xmp.
        var sidecar = SidecarCompanionFiles.SidecarPathFor(path);
        if (File.Exists(sidecar))
        {
            try
            {
                regions.AddRange(Read(BoundedXmlReader.Load(sidecar), header.Orientation));
            }
            catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                // A sidecar that can't be read adds no one; the picture's own XMP still counts.
            }
        }

        var (width, height) = header.UprightSize;
        return new PeopleOnFile(regions, header.Orientation, width, height);
    }

    /// <summary>The same box on the picture as people see it, after its orientation tag is applied.</summary>
    public static PeopleRegion Upright(PeopleRegion region, Orientation orientation)
    {
        if (!region.HasBox)
            return region;

        var (x, y) = (region.CenterX, region.CenterY);
        (x, y) = orientation switch
        {
            Orientation.TopRight => (1 - x, y),
            Orientation.BottomRight => (1 - x, 1 - y),
            Orientation.BottomLeft => (x, 1 - y),
            Orientation.LeftTop => (y, x),
            Orientation.RightTop => (1 - y, x),
            Orientation.RightBottom => (1 - y, 1 - x),
            Orientation.LeftBottom => (y, 1 - x),
            _ => (x, y),
        };
        var sideways = orientation is Orientation.LeftTop or Orientation.RightTop or Orientation.RightBottom or Orientation.LeftBottom;
        var (w, h) = sideways ? (region.Height, region.Width) : (region.Width, region.Height);
        return region with { Left = x - w / 2, Top = y - h / 2, Width = w, Height = h };
    }

    /// <summary>The name whose box holds a face found on the upright picture, or null.</summary>
    public static string? NameFor(PeopleOnFile people, FaceDetection face)
    {
        if (people.UprightWidth <= 0 || people.UprightHeight <= 0)
            return null;

        var x = face.NormalizedCenterX(people.UprightWidth);
        var y = face.NormalizedCenterY(people.UprightHeight);
        return people.Regions
            .Select(region => Upright(region, people.Orientation))
            .Where(region => region.Contains(x, y))
            .OrderBy(region => Math.Pow(region.CenterX - x, 2) + Math.Pow(region.CenterY - y, 2))
            .Select(region => region.Name)
            .FirstOrDefault();
    }

    /// <summary>Catalog tags for the named people, such as <c>person:jane-doe</c>.</summary>
    public static IEnumerable<string> PersonTags(IEnumerable<PeopleRegion> regions)
    {
        foreach (var region in regions)
        {
            if (TagGraphService.TryNormalizeTag("person:" + region.Name, out var tag, out _))
                yield return tag;
        }
    }

    private static string? Field(XElement element, XName name)
    {
        var value = (string?)element.Attribute(name) ?? (string?)element.Element(name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static bool TryNumber(string? text, out double value) =>
        double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
        double.IsFinite(value);
}
