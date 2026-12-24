using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Images.Services;

/// <summary>Shows a tool window's state in the dot in front of its status line.</summary>
internal static class StatusDotExtensions
{
    private const string ErrorBrushKey = "RedBrush";
    private const double DotSize = 8;
    private const double ErrorSize = 14;

    // A disc with an exclamation mark cut out of it.
    private static readonly Geometry ErrorShape = CreateErrorShape();

    /// <summary>
    /// Colors the dot. An error also turns it into a larger badge with an exclamation mark, because
    /// not everyone can tell the colors apart and High Contrast has no color of its own for errors.
    /// </summary>
    internal static void ShowStatus(this Ellipse dot, string brushKey)
    {
        var isError = brushKey == ErrorBrushKey;
        dot.SetResourceReference(Shape.FillProperty, brushKey);
        dot.Width = dot.Height = isError ? ErrorSize : DotSize;
        dot.Clip = isError ? ErrorShape : null;
    }

    private static Geometry CreateErrorShape()
    {
        const double center = ErrorSize / 2;
        var shape = new GeometryGroup
        {
            FillRule = FillRule.EvenOdd,
            Children =
            {
                new EllipseGeometry(new Point(center, center), center, center),
                new RectangleGeometry(new Rect(center - 1, 3, 2, 5)),
                new RectangleGeometry(new Rect(center - 1, 9, 2, 2))
            }
        };
        shape.Freeze();
        return shape;
    }
}
