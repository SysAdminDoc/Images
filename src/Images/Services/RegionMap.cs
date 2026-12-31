using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// V140-42: follows where the points of an upright picture go through crops, turns, flips and
/// resizes, so face and object regions saved on the picture can move with it.
/// </summary>
internal sealed class RegionMap
{
    // x' = a*x + b*y + c and y' = d*x + e*y + f, in pixels.
    private double _a = 1, _b, _c, _d, _e = 1, _f;

    // The same for a point of the picture as stored, before its orientation tag turned it upright,
    // to the upright source (V140-318).
    private double _sa = 1, _sb, _sc, _sd, _se = 1, _sf;

    private RegionMap(int width, int height)
    {
        SourceWidth = Width = Math.Max(1, width);
        SourceHeight = Height = Math.Max(1, height);
    }

    public static RegionMap Start(int uprightWidth, int uprightHeight) => new(uprightWidth, uprightHeight);

    /// <param name="storedOrientation">The EXIF orientation (1 to 8) the picture was turned upright by,
    /// so a JPEG's compression blocks can be counted from the corner of the picture as stored; 0 or 1
    /// when it was stored upright.</param>
    public static RegionMap Start(int uprightWidth, int uprightHeight, int storedOrientation)
    {
        var map = new RegionMap(uprightWidth, uprightHeight);
        double w = map.Width, h = map.Height;
        (map._sa, map._sb, map._sc, map._sd, map._se, map._sf) = storedOrientation switch
        {
            2 => (-1d, 0d, w, 0d, 1d, 0d),
            3 => (-1d, 0d, w, 0d, -1d, h),
            4 => (1d, 0d, 0d, 0d, -1d, h),
            5 => (0d, 1d, 0d, 1d, 0d, 0d),
            6 => (0d, -1d, w, 1d, 0d, 0d),
            7 => (0d, -1d, w, -1d, 0d, h),
            8 => (0d, 1d, 0d, -1d, 0d, h),
            _ => (1d, 0d, 0d, 0d, 1d, 0d),
        };
        return map;
    }

    public int SourceWidth { get; }
    public int SourceHeight { get; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>False after an edit, such as a perspective fix, that a rectangle can't follow.</summary>
    public bool CanMap { get; private set; } = true;

    /// <summary>How much a length on the upright source grows or shrinks on the edited picture.</summary>
    public double Scale => Math.Sqrt(Math.Abs((_a * _e) - (_b * _d)));

    public void Crop(int x, int y, int width, int height) => Then(1, 0, -x, 0, 1, -y, width, height);

    public void Resize(int width, int height)
        => Then((double)width / Width, 0, 0, 0, (double)height / Height, 0, width, height);

    public void FlipHorizontal() => Then(-1, 0, Width, 0, 1, 0, Width, Height);

    public void FlipVertical() => Then(1, 0, 0, 0, -1, Height, Width, Height);

    /// <summary>Clockwise around the center, onto a canvas of the given size (Magick grows it to fit).</summary>
    public void Rotate(double degrees, int width, int height)
    {
        var radians = degrees * Math.PI / 180;
        var (cos, sin) = (Math.Cos(radians), Math.Sin(radians));
        if (Math.Abs(Math.IEEERemainder(degrees, 90)) < 1e-9)
            (cos, sin) = (Math.Round(cos), Math.Round(sin));

        var (cx, cy) = (Width / 2d, Height / 2d);
        Then(cos, -sin, (-cos * cx) + (sin * cy) + (width / 2d),
             sin, cos, (-sin * cx) - (cos * cy) + (height / 2d),
             width, height);
    }

    public void Lose() => CanMap = false;

    /// <summary>Where a point of the upright source, in pixels, lands on the edited picture.</summary>
    public (double X, double Y) ToEdited(double x, double y) => ((_a * x) + (_b * y) + _c, (_d * x) + (_e * y) + _f);

    /// <summary>The point of the upright source, in pixels, that lands on this point of the edited picture.</summary>
    public (double X, double Y) ToSource(double x, double y)
    {
        var determinant = (_a * _e) - (_b * _d);
        var (dx, dy) = (x - _c, y - _f);
        return (((_e * dx) - (_b * dy)) / determinant, ((_a * dy) - (_d * dx)) / determinant);
    }

    /// <summary>Where a point of the picture as stored, in pixels, lands on the edited picture.</summary>
    public (double X, double Y) StoredToEdited(double x, double y)
        => ToEdited((_sa * x) + (_sb * y) + _sc, (_sd * x) + (_se * y) + _sf);

    /// <summary>The point of the picture as stored, in pixels, that lands on this point of the edited picture.</summary>
    public (double X, double Y) EditedToStored(double x, double y)
    {
        var (sourceX, sourceY) = ToSource(x, y);
        var determinant = (_sa * _se) - (_sb * _sd);
        var (dx, dy) = (sourceX - _sc, sourceY - _sf);
        return (((_se * dx) - (_sb * dy)) / determinant, ((_sa * dy) - (_sd * dx)) / determinant);
    }

    private void Then(double a, double b, double c, double d, double e, double f, int width, int height)
    {
        var (a0, b0, c0, d0, e0, f0) = (_a, _b, _c, _d, _e, _f);
        _a = (a * a0) + (b * d0);
        _b = (a * b0) + (b * e0);
        _c = (a * c0) + (b * f0) + c;
        _d = (d * a0) + (e * d0);
        _e = (d * b0) + (e * e0);
        _f = (d * c0) + (e * f0) + f;
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
    }

    /// <summary>
    /// Maps a rectangle given as fractions of the upright source onto the edited picture, as
    /// fractions of its size, clipped to it. Null when none of it is left.
    /// </summary>
    public (double Left, double Top, double Width, double Height)? Map(double left, double top, double width, double height)
    {
        var corners = new[]
        {
            Apply(left, top), Apply(left + width, top), Apply(left, top + height), Apply(left + width, top + height)
        };
        var x0 = Math.Max(0, corners.Min(p => p.X));
        var y0 = Math.Max(0, corners.Min(p => p.Y));
        var x1 = Math.Min(Width, corners.Max(p => p.X));
        var y1 = Math.Min(Height, corners.Max(p => p.Y));
        var isPoint = width <= 0 && height <= 0;
        if (isPoint ? x0 > x1 || y0 > y1 : x1 - x0 <= 1e-9 || y1 - y0 <= 1e-9)
            return null;

        return (x0 / Width, y0 / Height, (x1 - x0) / Width, (y1 - y0) / Height);

        (double X, double Y) Apply(double fx, double fy)
        {
            var (x, y) = (fx * SourceWidth, fy * SourceHeight);
            return ((_a * x) + (_b * y) + _c, (_d * x) + (_e * y) + _f);
        }
    }
}

/// <summary>
/// Moves the regions other programs save on a picture (Metadata Working Group <c>mwg-rs</c> and
/// Microsoft Photo <c>MP</c>) to where they belong after an edit. Regions sit on the picture as it
/// is stored, before its orientation tag is applied, so the old tag is undone first (the opposite
/// turn for a Microsoft rectangle on orientations 6 and 8).
/// </summary>
internal static class XmpRegions
{
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace MwgRs = "http://www.metadataworkinggroup.com/schemas/regions/";
    private static readonly XNamespace StArea = "http://ns.adobe.com/xmp/sType/Area#";
    private static readonly XNamespace StDim = "http://ns.adobe.com/xap/1.0/sType/Dimensions#";
    private static readonly XNamespace Mp = "http://ns.microsoft.com/photo/1.2/";
    private static readonly XNamespace MpRi = "http://ns.microsoft.com/photo/1.2/t/RegionInfo#";
    private static readonly XNamespace MpReg = "http://ns.microsoft.com/photo/1.2/t/Region#";
    private static readonly XNamespace XmpTiff = "http://ns.adobe.com/tiff/1.0/";

    /// <summary>Changes the regions in the picture's own descriptions. True when anything changed.</summary>
    public static bool Move(XDocument document, RegionMap map, int sourceOrientation, int targetOrientation)
    {
        if (!map.CanMap)
            return false;

        var changed = false;
        var descriptions = document.Descendants(Rdf + "RDF").Elements(Rdf + "Description").ToList();
        // Microsoft rectangles take the opposite turn on orientations 6 and 8 unless named MWG faces
        // sit beside them (PeopleRegions.MicrosoftOrientation). Checked before the MWG regions move,
        // since a crop can remove some, and after, for the turn they are saved with.
        var mwgBefore = PeopleRegions.HasNamedMwgFaces(document);
        foreach (var description in descriptions)
        {
            var (orientation, target) = Orientations(description);
            changed |= MoveMwg(description, map, orientation, target);
        }

        var mwgAfter = PeopleRegions.HasNamedMwgFaces(document);
        foreach (var description in descriptions)
        {
            var (orientation, target) = Orientations(description);
            changed |= MoveMicrosoft(
                description,
                map,
                PeopleRegions.MicrosoftOrientation(orientation, mwgBefore),
                PeopleRegions.MicrosoftOrientation(target, mwgAfter));
        }

        return changed;

        (int Orientation, int Target) Orientations(XElement description)
        {
            var orientation = sourceOrientation is >= 1 and <= 8 ? sourceOrientation : ReadXmpOrientation(description);
            return (orientation, targetOrientation is >= 1 and <= 8 ? targetOrientation : orientation);
        }
    }

    /// <summary>
    /// Applies the same move to the photo's own sidecar after an in-place edit: <c>photo.jpg.xmp</c>,
    /// or the <c>photo.xmp</c> it owns, where face names can live since V140-250 (V140-340).
    /// </summary>
    public static void MoveInSidecar(string imagePath, RegionMap? map, int sourceOrientation)
    {
        var sidecar = SidecarCompanionFiles.SidecarPathFor(imagePath);
        if (map is not { CanMap: true } || !File.Exists(sidecar))
            return;

        try
        {
            var document = BoundedXmlReader.Load(sidecar, LoadOptions.PreserveWhitespace);
            if (!Move(document, map, sourceOrientation, targetOrientation: 1))
                return;

            var temporary = sidecar + "." + Guid.NewGuid().ToString("N") + ".tmp";
            document.Save(temporary);
            AtomicFileReplace.Replace(temporary, sidecar);
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Log.For<RegionMap>().LogWarning(ex, "Could not move the regions in {Sidecar}", sidecar);
        }
    }

    private static bool MoveMwg(XElement description, RegionMap map, int orientation, int target)
    {
        var changed = false;
        foreach (var container in description.Elements(MwgRs + "Regions"))
        {
            var root = container.Element(Rdf + "Description") ?? container;
            var items = root.Element(MwgRs + "RegionList")?.Element(Rdf + "Bag")?.Elements(Rdf + "li").ToList() ?? [];
            foreach (var item in items)
            {
                var regionRoot = item.Element(Rdf + "Description") ?? item;
                var area = regionRoot.Element(MwgRs + "Area");
                if (area is null)
                    continue;

                var areaRoot = area.Element(Rdf + "Description") ?? area;
                var unit = Read(areaRoot, StArea + "unit");
                if (unit is not null && !unit.Equals("normalized", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!TryNumber(Read(areaRoot, StArea + "x"), out var x) || !TryNumber(Read(areaRoot, StArea + "y"), out var y))
                    continue;

                TryNumber(Read(areaRoot, StArea + "w"), out var w);
                TryNumber(Read(areaRoot, StArea + "h"), out var h);
                if (w <= 0 && h <= 0 && TryNumber(Read(areaRoot, StArea + "d"), out var d))
                    (w, h) = (d, d);

                var moved = MoveRectangle(map, x - (w / 2), y - (h / 2), w, h, orientation, target);
                if (moved is not { } r)
                {
                    item.Remove();
                }
                else
                {
                    Write(areaRoot, StArea + "x", r.Left + (r.Width / 2));
                    Write(areaRoot, StArea + "y", r.Top + (r.Height / 2));
                    if (Read(areaRoot, StArea + "w") is not null)
                        Write(areaRoot, StArea + "w", r.Width);
                    if (Read(areaRoot, StArea + "h") is not null)
                        Write(areaRoot, StArea + "h", r.Height);
                }

                changed = true;
            }

            var dimensions = root.Element(MwgRs + "AppliedToDimensions");
            if (dimensions is not null)
            {
                var dimensionsRoot = dimensions.Element(Rdf + "Description") ?? dimensions;
                var (width, height) = IsSideways(target) ? (map.Height, map.Width) : (map.Width, map.Height);
                WriteText(dimensionsRoot, StDim + "w", width.ToString(CultureInfo.InvariantCulture));
                WriteText(dimensionsRoot, StDim + "h", height.ToString(CultureInfo.InvariantCulture));
                WriteText(dimensionsRoot, StDim + "unit", "pixel");
                changed = true;
            }
        }

        return changed;
    }

    private static bool MoveMicrosoft(XElement description, RegionMap map, int orientation, int target)
    {
        var changed = false;
        foreach (var info in description.Elements(Mp + "RegionInfo"))
        {
            var root = info.Element(Rdf + "Description") ?? info;
            var items = root.Element(MpRi + "Regions")?.Element(Rdf + "Bag")?.Elements(Rdf + "li").ToList() ?? [];
            foreach (var item in items)
            {
                var regionRoot = item.Element(Rdf + "Description") ?? item;
                var parts = Read(regionRoot, MpReg + "Rectangle")?.Split(',');
                if (parts is not { Length: 4 } ||
                    !TryNumber(parts[0], out var x) || !TryNumber(parts[1], out var y) ||
                    !TryNumber(parts[2], out var w) || !TryNumber(parts[3], out var h))
                {
                    continue;
                }

                if (MoveRectangle(map, x, y, w, h, orientation, target) is { } r)
                    WriteText(regionRoot, MpReg + "Rectangle", string.Join(", ", Format(r.Left), Format(r.Top), Format(r.Width), Format(r.Height)));
                else
                    item.Remove();
                changed = true;
            }
        }

        return changed;
    }

    private static (double Left, double Top, double Width, double Height)? MoveRectangle(
        RegionMap map, double left, double top, double width, double height, int orientation, int target)
    {
        var upright = Transform(left, top, width, height, point => ToUpright(orientation, point));
        if (map.Map(upright.Left, upright.Top, upright.Width, upright.Height) is not { } moved)
            return null;

        return Transform(moved.Left, moved.Top, moved.Width, moved.Height, point => FromUpright(target, point));
    }

    private static (double Left, double Top, double Width, double Height) Transform(
        double left, double top, double width, double height, Func<(double X, double Y), (double X, double Y)> transform)
    {
        var corners = new[] { transform((left, top)), transform((left + width, top + height)) };
        var x0 = corners.Min(p => p.X);
        var y0 = corners.Min(p => p.Y);
        return (x0, y0, corners.Max(p => p.X) - x0, corners.Max(p => p.Y) - y0);
    }

    // EXIF orientation 1 to 8: where a point of the stored picture shows on the upright one.
    private static (double X, double Y) ToUpright(int orientation, (double X, double Y) p) => orientation switch
    {
        2 => (1 - p.X, p.Y),
        3 => (1 - p.X, 1 - p.Y),
        4 => (p.X, 1 - p.Y),
        5 => (p.Y, p.X),
        6 => (1 - p.Y, p.X),
        7 => (1 - p.Y, 1 - p.X),
        8 => (p.Y, 1 - p.X),
        _ => p,
    };

    private static (double X, double Y) FromUpright(int orientation, (double X, double Y) p) => orientation switch
    {
        2 => (1 - p.X, p.Y),
        3 => (1 - p.X, 1 - p.Y),
        4 => (p.X, 1 - p.Y),
        5 => (p.Y, p.X),
        6 => (p.Y, 1 - p.X),
        7 => (1 - p.Y, 1 - p.X),
        8 => (1 - p.Y, p.X),
        _ => p,
    };

    private static bool IsSideways(int orientation) => orientation is >= 5 and <= 8;

    private static int ReadXmpOrientation(XElement description)
        => int.TryParse(Read(description, XmpTiff + "Orientation"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value is >= 1 and <= 8
            ? value
            : 1;

    private static string? Read(XElement element, XName name)
        => element.Attribute(name)?.Value ?? element.Element(name)?.Value;

    private static void Write(XElement element, XName name, double value) => WriteText(element, name, Format(value));

    private static void WriteText(XElement element, XName name, string value)
    {
        if (element.Element(name) is { } child)
            child.Value = value;
        else
            element.SetAttributeValue(name, value);
    }

    private static bool TryNumber(string? text, out double value)
        => double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static string Format(double value)
        => Math.Clamp(value, 0, 1).ToString("0.######", CultureInfo.InvariantCulture);
}
