using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// V140-42: follows where the points of an upright picture go through crops, turns, flips and
/// resizes, so face and object regions saved on the picture can move with it. Since V140-367 also
/// through a straighten and a perspective fix, which is why the map is projective.
/// </summary>
internal sealed class RegionMap
{
    // x' = (a*x + b*y + c) / w and y' = (d*x + e*y + f) / w with w = g*x + h*y + i, in pixels. Only a
    // perspective fix makes g or h other than 0.
    private double _a = 1, _b, _c, _d, _e = 1, _f, _g, _h, _i = 1;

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

    /// <summary>False after a perspective fix whose corners don't make a picture a point can follow.</summary>
    public bool CanMap { get; private set; } = true;

    /// <summary>
    /// How much a length on the upright source grows or shrinks on the edited picture, at its center
    /// (the same everywhere unless a perspective fix stretched one side more than the other).
    /// </summary>
    public double Scale
    {
        get
        {
            var (cx, cy) = (SourceWidth / 2d, SourceHeight / 2d);
            var center = ToEdited(cx, cy);
            var right = ToEdited(cx + 1, cy);
            var down = ToEdited(cx, cy + 1);
            var area = ((right.X - center.X) * (down.Y - center.Y)) - ((right.Y - center.Y) * (down.X - center.X));
            return double.IsFinite(area) ? Math.Sqrt(Math.Abs(area)) : 1;
        }
    }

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

    /// <summary>
    /// A perspective fix: <paramref name="points"/> holds four (from x, from y, to x, to y) the way
    /// ImageMagick's perspective distort takes them, onto a picture of the given size.
    /// </summary>
    public void Perspective(IReadOnlyList<double> points, int width, int height)
    {
        if (points.Count != 16 || SolveHomography(points) is not { } m)
        {
            CanMap = false;
            return;
        }

        Then(m, width, height);
    }

    /// <summary>Where a point of the upright source, in pixels, lands on the edited picture.</summary>
    public (double X, double Y) ToEdited(double x, double y)
    {
        var w = (_g * x) + (_h * y) + _i;
        return (((_a * x) + (_b * y) + _c) / w, ((_d * x) + (_e * y) + _f) / w);
    }

    /// <summary>The point of the upright source, in pixels, that lands on this point of the edited picture.</summary>
    public (double X, double Y) ToSource(double x, double y)
    {
        // The inverse is the adjugate over the determinant, which the division by w cancels.
        var (ia, ib, ic) = ((_e * _i) - (_f * _h), (_c * _h) - (_b * _i), (_b * _f) - (_c * _e));
        var (id, ie, iff) = ((_f * _g) - (_d * _i), (_a * _i) - (_c * _g), (_c * _d) - (_a * _f));
        var (ig, ih, ii) = ((_d * _h) - (_e * _g), (_b * _g) - (_a * _h), (_a * _e) - (_b * _d));
        var w = (ig * x) + (ih * y) + ii;
        return (((ia * x) + (ib * y) + ic) / w, ((id * x) + (ie * y) + iff) / w);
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
        => Then([a, b, c, d, e, f, 0, 0, 1], width, height);

    // Follows the map so far with the 3x3 matrix t, given row by row.
    private void Then(double[] t, int width, int height)
    {
        double[] m = [_a, _b, _c, _d, _e, _f, _g, _h, _i];
        var r = new double[9];
        for (var row = 0; row < 3; row++)
        {
            for (var column = 0; column < 3; column++)
                r[(row * 3) + column] = (t[row * 3] * m[column]) + (t[(row * 3) + 1] * m[3 + column]) + (t[(row * 3) + 2] * m[6 + column]);
        }

        (_a, _b, _c, _d, _e, _f, _g, _h, _i) = (r[0], r[1], r[2], r[3], r[4], r[5], r[6], r[7], r[8]);
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
    }

    // The projective matrix taking each "from" point to its "to" point, with i = 1: eight equations in
    // eight unknowns, solved by elimination. Null when the corners don't pin one down.
    private static double[]? SolveHomography(IReadOnlyList<double> points)
    {
        var rows = new double[8, 9];
        for (var k = 0; k < 4; k++)
        {
            var (x, y, u, v) = (points[k * 4], points[(k * 4) + 1], points[(k * 4) + 2], points[(k * 4) + 3]);
            double[] first = [x, y, 1, 0, 0, 0, -u * x, -u * y, u];
            double[] second = [0, 0, 0, x, y, 1, -v * x, -v * y, v];
            for (var column = 0; column < 9; column++)
            {
                rows[k * 2, column] = first[column];
                rows[(k * 2) + 1, column] = second[column];
            }
        }

        for (var pivot = 0; pivot < 8; pivot++)
        {
            var best = pivot;
            for (var row = pivot + 1; row < 8; row++)
            {
                if (Math.Abs(rows[row, pivot]) > Math.Abs(rows[best, pivot]))
                    best = row;
            }

            if (Math.Abs(rows[best, pivot]) < 1e-12)
                return null;

            for (var column = 0; column < 9; column++)
                (rows[pivot, column], rows[best, column]) = (rows[best, column], rows[pivot, column]);

            for (var row = 0; row < 8; row++)
            {
                if (row == pivot)
                    continue;

                var factor = rows[row, pivot] / rows[pivot, pivot];
                for (var column = pivot; column < 9; column++)
                    rows[row, column] -= factor * rows[pivot, column];
            }
        }

        var h = new double[9];
        for (var k = 0; k < 8; k++)
            h[k] = rows[k, 8] / rows[k, k];
        h[8] = 1;
        return h.All(double.IsFinite) ? h : null;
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

        (double X, double Y) Apply(double fx, double fy) => ToEdited(fx * SourceWidth, fy * SourceHeight);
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
