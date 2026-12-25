using System.Globalization;
using System.Text.RegularExpressions;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

/// <summary>The encoded export that fits a size limit, with the quality and size it took.</summary>
public sealed record ExportSizeFit(byte[] Bytes, uint Quality, uint Width, uint Height);

/// <summary>The picture can't be made small enough. Nothing is written when this is thrown.</summary>
public sealed class ExportSizeLimitException(string message) : InvalidOperationException(message);

/// <summary>
/// V140-190: "Keep under" for exports. The highest quality up to the chosen one that fits is
/// used; the dimensions step down only when the quality floor still doesn't fit.
/// </summary>
public static partial class ExportSizeLimit
{
    public const uint QualityFloor = 40;
    private const uint MinimumSide = 16;
    private const int MaxResizeSteps = 12;

    /// <summary>
    /// Reads "1 MB", "1.5mb", "500 KB", "500k" or "800000 B". A plain number means KB. Units are
    /// decimal (1 MB is 1,000,000 bytes), the way upload forms count. Empty means no limit (0).
    /// </summary>
    public static bool TryParse(string? text, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(text))
            return true;

        var match = SizePattern().Match(text.Trim());
        if (!match.Success)
            return false;

        var number = match.Groups["n"].Value.Replace(',', '.');
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value <= 0)
            return false;

        var multiplier = match.Groups["u"].Value.ToLowerInvariant() switch
        {
            "b" => 1d,
            "m" or "mb" => 1_000_000d,
            _ => 1_000d
        };
        var result = value * multiplier;
        if (result < 1 || result > long.MaxValue / 2)
            return false;

        bytes = (long)Math.Floor(result);
        return true;
    }

    /// <summary>A size in the same decimal units the limit is typed in.</summary>
    public static string Describe(long bytes)
        => bytes >= 1_000_000
            ? (bytes / 1_000_000d).ToString("0.##", CultureInfo.CurrentCulture) + " MB"
            : bytes >= 1_000
                ? (bytes / 1_000d).ToString("0.#", CultureInfo.CurrentCulture) + " KB"
                : bytes.ToString(CultureInfo.CurrentCulture) + " B";

    /// <summary>Formats whose quality setting trades detail for size. The rest only get smaller by shrinking.</summary>
    internal static bool HasQualityKnob(MagickFormat format)
        => format is MagickFormat.Jpeg or MagickFormat.Jpg or MagickFormat.Jpe or MagickFormat.Pjpeg
            or MagickFormat.WebP or MagickFormat.Avif or MagickFormat.Heic or MagickFormat.Heif
            or MagickFormat.Jxl or MagickFormat.Jp2 or MagickFormat.J2k;

    /// <summary>Like <see cref="Fit"/>, but says why when nothing fits.</summary>
    internal static ExportSizeFit FitOrThrow(
        IMagickImage<float> prepared,
        uint quality,
        long limitBytes,
        Func<IMagickImage<float>, uint, byte[]> encode,
        CancellationToken cancellationToken = default)
        => Fit(prepared, quality, limitBytes, encode, cancellationToken)
           ?? throw new ExportSizeLimitException(Strings.Format(
               nameof(Strings.ExportSizeLimitUnreachableFormat),
               Describe(limitBytes),
               HasQualityKnob(prepared.Format) ? Math.Min(QualityFloor, quality) : quality));

    /// <param name="prepared">The picture ready to encode: format, background and metadata set.</param>
    /// <param name="quality">The quality chosen for the export, used as the ceiling.</param>
    /// <param name="encode">Encodes a picture at a quality, the same bytes the export writes.</param>
    /// <returns>Null when even the smallest size tried at the floor doesn't fit.</returns>
    internal static ExportSizeFit? Fit(
        IMagickImage<float> prepared,
        uint quality,
        long limitBytes,
        Func<IMagickImage<float>, uint, byte[]> encode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(encode);
        if (limitBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(limitBytes));

        var ceiling = Math.Clamp(quality, 1, 100);
        var floor = HasQualityKnob(prepared.Format) ? Math.Min(QualityFloor, ceiling) : ceiling;

        using (var full = prepared.Clone())
        {
            var fit = BestQuality(full, floor, ceiling, limitBytes, encode, cancellationToken, out var floorBytes);
            if (fit is not null)
                return fit;

            var scale = 1d;
            for (var step = 0; step < MaxResizeSteps; step++)
            {
                // Encoded size follows the pixel count, so the side scales by the square root.
                scale *= Math.Clamp(Math.Sqrt((double)limitBytes / Math.Max(1, floorBytes)) * 0.95, 0.25, 0.95);
                var width = (uint)Math.Round(prepared.Width * scale);
                var height = (uint)Math.Round(prepared.Height * scale);
                if (width < MinimumSide || height < MinimumSide)
                    return null;

                using var smaller = prepared.Clone();
                smaller.Resize(new MagickGeometry(width, height) { IgnoreAspectRatio = true });
                fit = BestQuality(smaller, floor, ceiling, limitBytes, encode, cancellationToken, out floorBytes);
                if (fit is not null)
                    return fit;
            }
        }

        return null;
    }

    private static ExportSizeFit? BestQuality(
        IMagickImage<float> image,
        uint floor,
        uint ceiling,
        long limitBytes,
        Func<IMagickImage<float>, uint, byte[]> encode,
        CancellationToken cancellationToken,
        out long floorBytes)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var top = encode(image, ceiling);
        floorBytes = top.LongLength;
        if (top.LongLength <= limitBytes)
            return new ExportSizeFit(top, ceiling, image.Width, image.Height);
        if (floor >= ceiling)
            return null;

        cancellationToken.ThrowIfCancellationRequested();
        var bottom = encode(image, floor);
        floorBytes = bottom.LongLength;
        if (bottom.LongLength > limitBytes)
            return null;

        var best = new ExportSizeFit(bottom, floor, image.Width, image.Height);
        var low = floor + 1;
        var high = ceiling - 1;
        while (low <= high)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var middle = low + (high - low) / 2;
            var bytes = encode(image, middle);
            if (bytes.LongLength <= limitBytes)
            {
                best = new ExportSizeFit(bytes, middle, image.Width, image.Height);
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return best;
    }

    [GeneratedRegex(@"^(?<n>\d+(?:[.,]\d+)?)\s*(?<u>b|k|kb|m|mb)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SizePattern();
}
