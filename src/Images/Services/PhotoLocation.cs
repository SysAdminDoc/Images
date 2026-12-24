using System.Globalization;

namespace Images.Services;

/// <summary>
/// Where a photo was taken, read from the photo itself, and the map link for it. Building the
/// link sends nothing; the browser opens it only when the person clicks it.
/// </summary>
public sealed record PhotoLocation
{
    private const string Degrees = "0.######";

    private PhotoLocation(double latitude, double longitude)
    {
        Latitude = latitude;
        Longitude = longitude;
    }

    public double Latitude { get; }

    public double Longitude { get; }

    /// <summary>The coordinates as the panel shows them, in the app's culture.</summary>
    public string Display => string.Format(CultureInfo.CurrentCulture, "{0:0.000000}, {1:0.000000}", Latitude, Longitude);

    /// <summary>Decimal degrees with a point in any culture, which map sites and the coordinates field read.</summary>
    public string CopyText => new GpsText(Latitude, Longitude, null).ToText();

    /// <summary>The OpenStreetMap page with a marker at the place, zoomed to street level.</summary>
    public string MapUrl
    {
        get
        {
            var latitude = Number(Latitude);
            var longitude = Number(Longitude);
            return $"https://www.openstreetmap.org/?mlat={latitude}&mlon={longitude}#map=15/{latitude}/{longitude}";
        }
    }

    /// <summary>The place, or null when either number is missing, not a number, or off the globe.</summary>
    public static PhotoLocation? TryCreate(double? latitude, double? longitude)
        => latitude is { } north && longitude is { } east &&
           double.IsFinite(north) && double.IsFinite(east) &&
           Math.Abs(north) <= 90 && Math.Abs(east) <= 180
            ? new PhotoLocation(north, east)
            : null;

    // Six decimals with a point, about ten centimeters; a tiny negative never shows as "-0".
    private static string Number(double value)
        => value.ToString(Degrees, CultureInfo.InvariantCulture) is var text && text == "-0" ? "0" : text;
}
