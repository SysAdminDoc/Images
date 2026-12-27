using System.Windows;

namespace Images.Services;

/// <summary>
/// Web Mercator in world units: the whole world is <see cref="WorldSize"/> square at zoom 0, and
/// every zoom level doubles it. A world unit times <see cref="Scale"/> is a screen pixel (DIP).
/// </summary>
public static class MapProjection
{
    public const double WorldSize = 256;

    /// <summary>Mercator stretches to infinity at the poles; the usual square map stops here.</summary>
    public const double MaxLatitude = 85.0511287798066;

    public static Point ToWorld(double latitude, double longitude)
    {
        var phi = Math.Clamp(latitude, -MaxLatitude, MaxLatitude) * Math.PI / 180;
        var x = (Math.Clamp(longitude, -180, 180) + 180) / 360 * WorldSize;
        var y = (0.5 - Math.Log(Math.Tan(Math.PI / 4 + phi / 2)) / (2 * Math.PI)) * WorldSize;
        return new Point(x, y);
    }

    public static (double Latitude, double Longitude) ToGeo(Point world)
    {
        var longitude = world.X / WorldSize * 360 - 180;
        var n = Math.PI * (1 - 2 * world.Y / WorldSize);
        var latitude = Math.Atan(Math.Sinh(n)) * 180 / Math.PI;
        return (latitude, longitude);
    }

    public static double Scale(int zoom) => Math.Pow(2, zoom);
}
