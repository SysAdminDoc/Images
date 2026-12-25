using ImageMagick;

namespace Images.Services;

/// <summary>
/// The ISO a photo was taken at. The standard field (ISOSpeedRatings) holds 16 bits, so a camera
/// shooting above 65535 stores 65535 there and the real value in a 32-bit field: ISOSpeed or
/// RecommendedExposureIndex, depending on the brand. The Details pane and the catalog both read
/// it here.
/// </summary>
public static class ExifIso
{
    private const ushort Saturated = ushort.MaxValue;

    public static uint? Read(IExifProfile profile)
    {
        var ratings = profile.GetValue(ExifTag.ISOSpeedRatings)?.Value;
        ushort? rated = ratings is { Length: > 0 } && ratings[0] > 0 ? ratings[0] : null;
        if (rated is not null and not Saturated)
            return rated;

        foreach (var tag in new[] { ExifTag.ISOSpeed, ExifTag.RecommendedExposureIndex, ExifTag.StandardOutputSensitivity })
        {
            if (profile.GetValue(tag)?.Value is > 0 and var value)
                return value;
        }

        return rated;
    }
}
