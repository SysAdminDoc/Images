namespace Images.Services;

/// <summary>
/// V140-226: finds, outlines and moves annotations already placed, so the annotation window can
/// select one, drag it, and change its color, size or text before Apply. Every value is in the
/// picture's own pixels.
/// </summary>
public static class ImageAnnotationEditing
{
    // How much of a text item's size its letters take up: average glyph width and line height.
    private const double GlyphWidth = 0.6;
    private const double LineHeight = 1.35;

    /// <summary>The topmost item at the point, or -1. <paramref name="tolerance"/> widens thin strokes.</summary>
    public static int HitTest(IReadOnlyList<ImageAnnotationItem> items, double x, double y, double tolerance)
    {
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (Hits(items[i], x, y, tolerance))
                return i;
        }

        return -1;
    }

    /// <summary>The box the item covers, for its selection outline.</summary>
    public static (double X, double Y, double Width, double Height) Bounds(ImageAnnotationItem item)
    {
        switch (item.Kind)
        {
            case ImageAnnotationKind.Text:
                var lines = item.Text.Split('\n');
                return (item.X, item.Y, Math.Max(1, lines.Max(line => line.Length)) * item.FontSize * GlyphWidth, lines.Length * item.FontSize * LineHeight);
            case ImageAnnotationKind.Number:
                var radius = NumberRadius(item);
                return (item.X - radius, item.Y - radius, radius * 2, radius * 2);
            case ImageAnnotationKind.Arrow:
            case ImageAnnotationKind.Freehand:
                var points = Outline(item);
                if (points.Count == 0)
                    return (item.X, item.Y, 0, 0);
                var left = points.Min(point => point.X);
                var top = points.Min(point => point.Y);
                return (left, top, points.Max(point => point.X) - left, points.Max(point => point.Y) - top);
            default:
                return (Math.Min(item.X, item.X + item.Width), Math.Min(item.Y, item.Y + item.Height), Math.Abs(item.Width), Math.Abs(item.Height));
        }
    }

    /// <summary>The same item moved by the offset, its curve and pen points included.</summary>
    public static ImageAnnotationItem Move(ImageAnnotationItem item, double dx, double dy)
    {
        var points = item.Points.Select(point => new ImageAnnotationPoint(point.X + dx, point.Y + dy)).ToList();
        return item.Kind == ImageAnnotationKind.Freehand
            ? item with { Points = points }
            : item with { X = item.X + dx, Y = item.Y + dy, EndX = item.EndX + dx, EndY = item.EndY + dy, Points = points };
    }

    private static bool Hits(ImageAnnotationItem item, double x, double y, double tolerance)
    {
        if (item.Kind is ImageAnnotationKind.Arrow or ImageAnnotationKind.Freehand)
        {
            var reach = tolerance + item.StrokeWidth / 2;
            var points = Outline(item);
            for (var i = 1; i < points.Count; i++)
            {
                if (DistanceToSegment(x, y, points[i - 1], points[i]) <= reach)
                    return true;
            }

            return points.Count == 1 && Math.Sqrt(Math.Pow(points[0].X - x, 2) + Math.Pow(points[0].Y - y, 2)) <= reach;
        }

        var (left, top, width, height) = Bounds(item);
        return x >= left - tolerance && x <= left + width + tolerance && y >= top - tolerance && y <= top + height + tolerance;
    }

    private static double NumberRadius(ImageAnnotationItem item) => Math.Max(12, item.FontSize * 0.55);

    // An arrow is drawn as a cubic curve through its four points, or a straight line without them.
    private static List<ImageAnnotationPoint> Outline(ImageAnnotationItem item)
    {
        if (item.Kind == ImageAnnotationKind.Freehand)
            return item.Points.ToList();
        if (item.Points.Count < 4)
            return [new(item.X, item.Y), new(item.EndX, item.EndY)];

        var (p0, p1, p2, p3) = (item.Points[0], item.Points[1], item.Points[2], item.Points[3]);
        var curve = new List<ImageAnnotationPoint>(17);
        for (var step = 0; step <= 16; step++)
        {
            var t = step / 16.0;
            var u = 1 - t;
            curve.Add(new ImageAnnotationPoint(
                u * u * u * p0.X + 3 * u * u * t * p1.X + 3 * u * t * t * p2.X + t * t * t * p3.X,
                u * u * u * p0.Y + 3 * u * u * t * p1.Y + 3 * u * t * t * p2.Y + t * t * t * p3.Y));
        }

        return curve;
    }

    private static double DistanceToSegment(double x, double y, ImageAnnotationPoint a, ImageAnnotationPoint b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var lengthSquared = dx * dx + dy * dy;
        var t = lengthSquared == 0 ? 0 : Math.Clamp(((x - a.X) * dx + (y - a.Y) * dy) / lengthSquared, 0, 1);
        var nearX = a.X + t * dx;
        var nearY = a.Y + t * dy;
        return Math.Sqrt((x - nearX) * (x - nearX) + (y - nearY) * (y - nearY));
    }
}
