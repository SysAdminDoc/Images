using System.Globalization;
using System.IO;
using System.Xml.Linq;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

public static class FaceMwgRegionService
{
    private static readonly XNamespace X = "adobe:ns:meta/";
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace MwgRs = "http://www.metadataworkinggroup.com/schemas/regions/";
    private static readonly XNamespace StArea = "http://ns.adobe.com/xmp/sType/Area#";
    private static readonly XNamespace Imv = "https://github.com/SysAdminDoc/Images/ns/1.0/";

    public static XDocument BuildDraft(FaceDetectionResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!result.Success)
            throw new ArgumentException(Strings.FaceMwgDetectionRequired, nameof(result));

        var orientation = File.Exists(result.SourcePath) ? ReadOrientation(result.SourcePath) : Orientation.Undefined;
        var (storedWidth, storedHeight) = IsSideways(orientation)
            ? (result.ImageHeight, result.ImageWidth)
            : (result.ImageWidth, result.ImageHeight);
        var regions = result.Faces.Select((face, index) =>
            new XElement(
                Rdf + "li",
                new XAttribute(Rdf + "parseType", "Resource"),
                new XElement(MwgRs + "Name", Strings.Format(nameof(Strings.FaceMwgUnassignedFaceFormat), index + 1)),
                new XElement(MwgRs + "Type", "Face"),
                BuildArea(face, result.ImageWidth, result.ImageHeight, orientation),
                new XElement(
                    Imv + "DetectionConfidence",
                    face.Confidence.ToString("0.######", CultureInfo.InvariantCulture))))
            .ToArray();

        var bag = new XElement(Rdf + "Bag", regions);
        var regionList = new XElement(MwgRs + "RegionList", bag);
        var regionContainer = new XElement(
            MwgRs + "Regions",
            new XAttribute(Rdf + "parseType", "Resource"),
            regionList);
        var description = new XElement(
            Rdf + "Description",
            new XAttribute(Imv + "FaceRegionDraft", "true"),
            new XAttribute(Imv + "FaceRegionSourceWidth", storedWidth),
            new XAttribute(Imv + "FaceRegionSourceHeight", storedHeight),
            regionContainer);
        var rdf = new XElement(Rdf + "RDF", description);
        var root = new XElement(
            X + "xmpmeta",
            new XAttribute(XNamespace.Xmlns + "x", X.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "rdf", Rdf.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "mwg-rs", MwgRs.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "stArea", StArea.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "imv", Imv.NamespaceName),
            rdf);
        var document = new XDocument(root);
        return document;
    }

    internal static Orientation ReadOrientation(string path)
    {
        using var header = MagickSafeReader.Ping(path);
        return header.Orientation;
    }

    /// <summary>
    /// Faces are found on the upright picture, but other programs place a region on the picture as
    /// it is stored, before its orientation tag is applied.
    /// </summary>
    internal static XElement BuildArea(FaceDetection face, int uprightWidth, int uprightHeight, Orientation orientation)
    {
        var x = face.NormalizedCenterX(uprightWidth);
        var y = face.NormalizedCenterY(uprightHeight);
        var width = face.NormalizedWidth(uprightWidth);
        var height = face.NormalizedHeight(uprightHeight);
        (x, y) = orientation switch
        {
            Orientation.TopRight => (1 - x, y),
            Orientation.BottomRight => (1 - x, 1 - y),
            Orientation.BottomLeft => (x, 1 - y),
            Orientation.LeftTop => (y, x),
            Orientation.RightTop => (y, 1 - x),
            Orientation.RightBottom => (1 - y, 1 - x),
            Orientation.LeftBottom => (1 - y, x),
            _ => (x, y),
        };
        if (IsSideways(orientation))
            (width, height) = (height, width);

        return new XElement(
            MwgRs + "Area",
            new XAttribute(Rdf + "parseType", "Resource"),
            new XAttribute(StArea + "x", Format(x)),
            new XAttribute(StArea + "y", Format(y)),
            new XAttribute(StArea + "w", Format(width)),
            new XAttribute(StArea + "h", Format(height)),
            new XAttribute(StArea + "unit", "normalized"));
    }

    private static bool IsSideways(Orientation orientation)
        => orientation is Orientation.LeftTop or Orientation.RightTop or
            Orientation.RightBottom or Orientation.LeftBottom;

    private static string Format(double value) =>
        Math.Clamp(value, 0, 1).ToString("0.######", CultureInfo.InvariantCulture);
}
