using Images.Localization;
using System.Buffers.Binary;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// One shape file record on the map: an island, a country's border or a state line. Its geometry
/// is in <see cref="MapProjection"/> world units and comes thinned for the zoomed-out levels.
/// </summary>
public sealed class MapShape
{
    // Zoom levels up to each limit draw the thinned copy at the same index; closer in, the full one.
    internal static readonly int[] DetailLimits = [1, 3];

    private readonly Geometry[] _details;

    internal MapShape(Rect bounds, Geometry[] details)
    {
        Bounds = bounds;
        _details = details;
    }

    public Rect Bounds { get; }

    public Geometry GeometryFor(int zoom)
    {
        for (var i = 0; i < DetailLimits.Length; i++)
        {
            if (zoom <= DetailLimits[i])
                return _details[i];
        }

        return _details[^1];
    }
}

/// <summary>A layer of shapes: filled (land) or drawn as lines (borders).</summary>
public sealed class MapShapeLayer(IReadOnlyList<MapShape> shapes, bool isFilled, int pointCount)
{
    public IReadOnlyList<MapShape> Shapes { get; } = shapes;
    public bool IsFilled { get; } = isFilled;
    public int PointCount { get; } = pointCount;
}

/// <summary>
/// The optional Natural Earth 1:50m map shapes staged under Codecs\NaturalEarth by
/// scripts/Prepare-NaturalEarthBundle.ps1 (public domain). Reading them touches only those files;
/// a missing or damaged file leaves its layer out and the map shows pins on a plain background.
/// </summary>
public sealed class NaturalEarthShapes
{
    public const string LandFile = "ne_50m_land.shp";
    public const string CountriesFile = "ne_50m_admin_0_boundary_lines_land.shp";
    public const string StatesFile = "ne_50m_admin_1_states_provinces_lines.shp";

    private static readonly ILogger Log = Images.Services.Log.Get(nameof(NaturalEarthShapes));

    // How far apart, in DIPs at the deepest zoom of a thinned copy, two kept points must be.
    private const double ThinningDips = 0.75;

    public static string DefaultFolder { get; } = Path.Combine(AppContext.BaseDirectory, "Codecs", "NaturalEarth");

    public static NaturalEarthShapes Empty { get; } = new(null, null, null);

    private NaturalEarthShapes(MapShapeLayer? land, MapShapeLayer? countries, MapShapeLayer? states)
    {
        Land = land;
        Countries = countries;
        States = states;
    }

    public MapShapeLayer? Land { get; }
    public MapShapeLayer? Countries { get; }
    public MapShapeLayer? States { get; }

    public bool IsAvailable => Land is not null || Countries is not null || States is not null;

    /// <summary>Reads whichever of the three layers are in <paramref name="folder"/>. Never throws.</summary>
    public static NaturalEarthShapes Load(string folder, CancellationToken cancellationToken = default)
        => new(
            LoadLayer(Path.Combine(folder, LandFile), filled: true, cancellationToken),
            LoadLayer(Path.Combine(folder, CountriesFile), filled: false, cancellationToken),
            LoadLayer(Path.Combine(folder, StatesFile), filled: false, cancellationToken));

    internal static MapShapeLayer? LoadLayer(string path, bool filled, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            using var stream = File.OpenRead(path);
            var records = ShapefileReader.Read(stream);
            var shapes = new List<MapShape>(records.Count);
            var points = 0;
            foreach (var parts in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var projected = parts
                    .Select(part => part.Select(point => MapProjection.ToWorld(point.Y, point.X)).ToArray())
                    .Where(part => part.Length >= (filled ? 3 : 2))
                    .ToArray();
                if (projected.Length == 0)
                    continue;

                points += projected.Sum(part => part.Length);
                var bounds = Rect.Empty;
                foreach (var part in projected)
                {
                    foreach (var point in part)
                        bounds.Union(point);
                }

                var details = new Geometry[MapShape.DetailLimits.Length + 1];
                for (var i = 0; i < MapShape.DetailLimits.Length; i++)
                    details[i] = Build(projected, filled, ThinningDips / MapProjection.Scale(MapShape.DetailLimits[i]));
                details[^1] = Build(projected, filled, 0);
                shapes.Add(new MapShape(bounds, details));
            }

            return new MapShapeLayer(shapes, filled, points);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or EndOfStreamException)
        {
            Log.LogWarning(ex, "Could not read the map shapes in {Path}", path);
            return null;
        }
    }

    // A frozen geometry can be drawn from the UI thread although it was made on a worker.
    private static Geometry Build(Point[][] parts, bool filled, double minimumStep)
    {
        var geometry = new StreamGeometry { FillRule = FillRule.EvenOdd };
        using (var context = geometry.Open())
        {
            foreach (var part in parts)
            {
                var kept = Thin(part, minimumStep);
                if (kept.Count < (filled ? 3 : 2))
                    continue;

                context.BeginFigure(kept[0], isFilled: filled, isClosed: filled);
                context.PolyLineTo(kept.GetRange(1, kept.Count - 1), isStroked: true, isSmoothJoin: false);
            }
        }

        geometry.Freeze();
        return geometry;
    }

    // Keeps a point only once it is a step away from the last one kept, and always the last.
    private static List<Point> Thin(Point[] part, double minimumStep)
    {
        var kept = new List<Point>(minimumStep <= 0 ? part.Length : 16) { part[0] };
        var limit = minimumStep * minimumStep;
        for (var i = 1; i < part.Length - 1; i++)
        {
            if ((part[i] - kept[^1]).LengthSquared >= limit)
                kept.Add(part[i]);
        }

        if (part.Length > 1)
            kept.Add(part[^1]);
        return kept;
    }
}

/// <summary>
/// Reads the geometry of an ESRI shape file (.shp): polylines and polygons, with or without Z and
/// M values, as parts of longitude/latitude points. Other shape types are skipped.
/// </summary>
internal static class ShapefileReader
{
    private const int FileCode = 9994;
    private const int Version = 1000;
    private const int HeaderLength = 100;

    // Keeps a damaged count from asking for gigabytes.
    private const int MaxPointsPerRecord = 10_000_000;

    public static List<List<(double X, double Y)[]>> Read(Stream stream)
    {
        var header = new byte[HeaderLength];
        stream.ReadExactly(header);
        if (BinaryPrimitives.ReadInt32BigEndian(header) != FileCode ||
            BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(28)) != Version)
        {
            throw new InvalidDataException(Strings.ShapesNotShapeFile);
        }

        var records = new List<List<(double X, double Y)[]>>();
        var recordHeader = new byte[8];
        while (true)
        {
            var read = stream.ReadAtLeast(recordHeader, recordHeader.Length, throwOnEndOfStream: false);
            if (read == 0)
                break;
            if (read < recordHeader.Length)
                throw new InvalidDataException(Strings.ShapesShapeFileEndsInsideRecordHeader);

            // The length counts 16-bit words.
            var length = (long)BinaryPrimitives.ReadInt32BigEndian(recordHeader.AsSpan(4)) * 2;
            if (length < 4 || length > int.MaxValue)
                throw new InvalidDataException(Strings.ShapesShapeFileRecordHasImpossibleLength);

            var content = new byte[length];
            stream.ReadExactly(content);
            if (ReadParts(content) is { } parts)
                records.Add(parts);
        }

        return records;
    }

    private static List<(double X, double Y)[]>? ReadParts(byte[] content)
    {
        var type = BinaryPrimitives.ReadInt32LittleEndian(content);
        if (type is not (3 or 5 or 13 or 15 or 23 or 25))
            return null;

        // Type, a 32-byte box, the part count and the point count come first.
        if (content.Length < 44)
            throw new InvalidDataException(Strings.ShapesShapeFileRecordIsTooShort);

        var partCount = BinaryPrimitives.ReadInt32LittleEndian(content.AsSpan(36));
        var pointCount = BinaryPrimitives.ReadInt32LittleEndian(content.AsSpan(40));
        if (partCount < 0 || pointCount < 0 || pointCount > MaxPointsPerRecord ||
            44L + partCount * 4L + pointCount * 16L > content.Length)
        {
            throw new InvalidDataException(Strings.ShapesShapeFileRecordHoldsMorePoints);
        }

        var starts = new int[partCount + 1];
        for (var i = 0; i < partCount; i++)
            starts[i] = BinaryPrimitives.ReadInt32LittleEndian(content.AsSpan(44 + i * 4));
        starts[partCount] = pointCount;

        var points = content.AsSpan(44 + partCount * 4);
        var parts = new List<(double X, double Y)[]>(partCount);
        for (var i = 0; i < partCount; i++)
        {
            if (starts[i] < 0 || starts[i] > starts[i + 1] || starts[i + 1] > pointCount)
                throw new InvalidDataException(Strings.ShapesShapeFilePartStartsOutsideIts);

            var part = new (double X, double Y)[starts[i + 1] - starts[i]];
            for (var p = 0; p < part.Length; p++)
            {
                var offset = (starts[i] + p) * 16;
                part[p] = (
                    BinaryPrimitives.ReadDoubleLittleEndian(points[offset..]),
                    BinaryPrimitives.ReadDoubleLittleEndian(points[(offset + 8)..]));
            }

            if (part.Length > 0 && part.All(point => double.IsFinite(point.X) && double.IsFinite(point.Y)))
                parts.Add(part);
        }

        return parts;
    }
}
