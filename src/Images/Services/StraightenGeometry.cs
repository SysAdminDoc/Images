namespace Images.Services;

/// <summary>
/// The crop tool's straighten slider. The picture turns inside its own frame and only the largest
/// rectangle of its shape that fits inside the turned picture is kept, so no corner is ever blank.
/// A crop drawn on the frame is a crop of that kept rectangle, shown enlarged to fill the frame.
/// </summary>
internal static class StraightenGeometry
{
    public const double MaxDegrees = 15;

    /// <summary>Closer to level than this counts as level, so the slider settles on zero.</summary>
    public const double SnapDegrees = 0.2;

    public static double Snap(double degrees)
    {
        if (!double.IsFinite(degrees) || Math.Abs(degrees) < SnapDegrees)
            return 0;
        return Math.Clamp(Math.Round(degrees * 20) / 20, -MaxDegrees, MaxDegrees);
    }

    /// <summary>The share of each side the kept rectangle has, 1 when the picture isn't turned.</summary>
    public static double KeptScale(int width, int height, double degrees)
    {
        if (width <= 0 || height <= 0 || degrees == 0)
            return 1;

        var radians = Math.Abs(degrees) * Math.PI / 180;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        return Math.Min(width / (width * cos + height * sin), height / (width * sin + height * cos));
    }

    /// <summary>
    /// The kept rectangle's size in the picture's own pixels, a pixel in from each side, where the
    /// turn blends the edge with the empty canvas around it.
    /// </summary>
    public static (int Width, int Height) KeptSize(int width, int height, double degrees)
    {
        if (degrees == 0)
            return (width, height);

        var scale = KeptScale(width, height, degrees);
        return (Math.Max(1, (int)Math.Floor(width * scale) - 2), Math.Max(1, (int)Math.Floor(height * scale) - 2));
    }

    /// <summary>A crop drawn on the straightened frame, in the kept rectangle's pixels.</summary>
    public static PixelSelection ToKept(PixelSelection crop, int width, int height, double degrees)
    {
        var (keptWidth, keptHeight) = KeptSize(width, height, degrees);
        var scaleX = (double)keptWidth / width;
        var scaleY = (double)keptHeight / height;
        var left = Math.Clamp((int)Math.Floor(crop.X * scaleX), 0, keptWidth - 1);
        var top = Math.Clamp((int)Math.Floor(crop.Y * scaleY), 0, keptHeight - 1);
        var right = Math.Clamp((int)Math.Ceiling((crop.X + crop.Width) * scaleX), left + 1, keptWidth);
        var bottom = Math.Clamp((int)Math.Ceiling((crop.Y + crop.Height) * scaleY), top + 1, keptHeight);
        return new PixelSelection(left, top, right - left, bottom - top);
    }
}
