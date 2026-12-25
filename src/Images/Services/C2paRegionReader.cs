using System.Text.Json;
using System.Windows;

namespace Images.Services;

/// <summary>One outline to draw, as fractions of the picture (0 to 1), and its label.</summary>
public sealed record C2paRegionOutline(string? Name, IReadOnlyList<Point> Points);

public enum C2paRegionShape
{
    Rectangle,
    Circle,
    Polygon,
}

/// <summary>
/// One spatial region of interest from a C2PA manifest (C2PA 2.4 section 18.2). A rectangle has
/// its top-left origin and a size, a circle its center and diameter (the width), and a polygon its
/// vertices. Values are pixels, or percent of the picture when <see cref="Percent"/> is set.
/// </summary>
public sealed record C2paRegion(
    string? Name,
    string? Description,
    C2paRegionShape Shape,
    bool Percent,
    Point Origin,
    double Width,
    double Height,
    IReadOnlyList<Point> Vertices)
{
    /// <summary>The outline as fractions of the picture (0 to 1), or empty when it can't be placed.</summary>
    public IReadOnlyList<Point> Outline(double assetWidth, double assetHeight)
    {
        var (scaleX, scaleY) = Percent ? (0.01, 0.01) : (1 / assetWidth, 1 / assetHeight);
        if (!double.IsFinite(scaleX) || !double.IsFinite(scaleY) || scaleX <= 0 || scaleY <= 0)
            return [];

        Point Scale(double x, double y) => new(x * scaleX, y * scaleY);
        switch (Shape)
        {
            case C2paRegionShape.Rectangle when Width > 0 && Height > 0:
                return
                [
                    Scale(Origin.X, Origin.Y),
                    Scale(Origin.X + Width, Origin.Y),
                    Scale(Origin.X + Width, Origin.Y + Height),
                    Scale(Origin.X, Origin.Y + Height),
                ];
            case C2paRegionShape.Circle when Width > 0:
                return Enumerable.Range(0, 32)
                    .Select(step => step * Math.PI / 16)
                    .Select(angle => Scale(Origin.X + Math.Cos(angle) * Width / 2, Origin.Y + Math.Sin(angle) * Width / 2))
                    .ToList();
            case C2paRegionShape.Polygon when Vertices.Count >= 3:
                return Vertices.Select(vertex => Scale(vertex.X, vertex.Y)).ToList();
            default:
                return [];
        }
    }
}

/// <summary>
/// V140-182: reads the spatial regions a manifest ties to its actions (<c>changes</c>) and to any
/// assertion (<c>metadata.regionOfInterest</c>), as c2patool reports them. Temporal, textual and
/// other ranges have nothing to draw on a still picture and are left out.
/// </summary>
internal static class C2paRegionReader
{
    public static void Collect(string label, JsonElement assertion, List<C2paRegion> regions)
    {
        if (label.StartsWith("c2pa.actions", StringComparison.OrdinalIgnoreCase) &&
            assertion.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("actions", out var actions) && actions.ValueKind == JsonValueKind.Array)
        {
            foreach (var action in actions.EnumerateArray())
            {
                if (action.ValueKind == JsonValueKind.Object && action.TryGetProperty("changes", out var changes))
                    AddRegionMaps(changes, regions);
            }
        }

        foreach (var holder in new[] { assertion, assertion.TryGetProperty("data", out var inner) ? inner : default })
        {
            if (holder.ValueKind == JsonValueKind.Object &&
                holder.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object &&
                metadata.TryGetProperty("regionOfInterest", out var roi))
            {
                AddRegionMaps(roi, regions);
            }
        }
    }

    private static void AddRegionMaps(JsonElement maps, List<C2paRegion> regions)
    {
        var list = maps.ValueKind switch
        {
            JsonValueKind.Array => maps.EnumerateArray().ToList(),
            JsonValueKind.Object => [maps],
            _ => [],
        };
        foreach (var map in list)
        {
            if (map.ValueKind != JsonValueKind.Object || !map.TryGetProperty("region", out var ranges) || ranges.ValueKind != JsonValueKind.Array)
                continue;

            var name = Text(map, "name");
            var description = Text(map, "description");
            foreach (var range in ranges.EnumerateArray())
            {
                if (range.ValueKind == JsonValueKind.Object &&
                    string.Equals(Text(range, "type"), "spatial", StringComparison.OrdinalIgnoreCase) &&
                    range.TryGetProperty("shape", out var shape) && Shape(shape, name, description) is { } region)
                {
                    regions.Add(region);
                }
            }
        }
    }

    private static C2paRegion? Shape(JsonElement shape, string? name, string? description)
    {
        if (shape.ValueKind != JsonValueKind.Object)
            return null;

        var kind = Text(shape, "type")?.ToLowerInvariant() switch
        {
            "rectangle" => C2paRegionShape.Rectangle,
            "circle" => C2paRegionShape.Circle,
            "polygon" => C2paRegionShape.Polygon,
            _ => (C2paRegionShape?)null,
        };
        if (kind is null)
            return null;

        var percent = string.Equals(Text(shape, "unit"), "percent", StringComparison.OrdinalIgnoreCase);
        var origin = shape.TryGetProperty("origin", out var originElement) && ReadPoint(originElement) is { } point ? point : new Point();
        var vertices = shape.TryGetProperty("vertices", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(ReadPoint).Where(item => item is not null).Select(item => item!.Value).ToList()
            : [];
        return new C2paRegion(name, description, kind.Value, percent, origin, Number(shape, "width"), Number(shape, "height"), vertices);
    }

    private static Point? ReadPoint(JsonElement element)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty("x", out var x) && x.TryGetDouble(out var px) && double.IsFinite(px) &&
           element.TryGetProperty("y", out var y) && y.TryGetDouble(out var py) && double.IsFinite(py)
            ? new Point(px, py)
            : null;

    private static double Number(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : 0;

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : null;
}
