using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

/// <summary>How colors the output can't print are brought into its gamut.</summary>
public enum SoftProofIntent
{
    RelativeColorimetric,
    Perceptual,
}

/// <summary>
/// V140-131: an output profile to proof against, read and checked once. <see cref="DisplayProfile"/>
/// is the profile the shown pixels are in: the monitor's when color management targets it, or null
/// for sRGB.
/// </summary>
public sealed record SoftProofSettings(
    byte[] Profile,
    string ProfileName,
    SoftProofIntent Intent,
    bool BlackPointCompensation,
    bool GamutWarning,
    byte[]? DisplayProfile = null);

/// <summary>
/// Shows on screen how a picture will come out in print or on press. The shown pixels go to the
/// output profile with the chosen intent and back to the display relative colorimetrically, through
/// ImageMagick's LittleCMS, the same engine the color-managed view uses. The gamut warning paints the
/// pixels the output can't reach.
/// </summary>
public static class SoftProofService
{
    /// <summary>How far, in CIE 1976 ΔE, a color may move on a round trip through the output and still count as printable.</summary>
    public const double GamutThreshold = 5.0;

    // An output profile is a few KB to a few MB; anything past this isn't one.
    private const long MaxProfileBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Reads the output profile at <paramref name="path"/>. Returns null with the reason when it
    /// isn't an ICC profile a picture can be converted to (a device link or abstract profile, say).
    /// </summary>
    public static SoftProofSettings? Load(
        string path,
        SoftProofIntent intent,
        bool blackPointCompensation,
        bool gamutWarning,
        byte[]? displayProfile,
        out string? reason)
    {
        reason = null;
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                reason = Strings.Format(nameof(Strings.SoftProofFileMissingFormat), path);
                return null;
            }

            if (file.Length is < 132 or > MaxProfileBytes)
            {
                reason = Strings.Format(nameof(Strings.SoftProofInvalidProfileFormat), file.Name);
                return null;
            }

            var bytes = File.ReadAllBytes(path);
            if (DescribeProfile(bytes) is not { } description)
            {
                reason = Strings.Format(nameof(Strings.SoftProofInvalidOutputProfileFormat), file.Name);
                return null;
            }

            return new SoftProofSettings(bytes, description, intent, blackPointCompensation, gamutWarning, displayProfile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            reason = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// The profile's name, or null when it isn't a device profile for a printer, display or color
    /// space in RGB, CMYK or gray. Read from the ICC header (ICC.1:2022 section 7.2) and its 'desc' tag.
    /// </summary>
    internal static string? DescribeProfile(byte[] bytes)
    {
        if (bytes.Length < 132 || bytes[36] != (byte)'a' || bytes[37] != (byte)'c' || bytes[38] != (byte)'s' || bytes[39] != (byte)'p')
            return null;

        var deviceClass = System.Text.Encoding.ASCII.GetString(bytes, 12, 4);
        var space = System.Text.Encoding.ASCII.GetString(bytes, 16, 4);
        if (deviceClass is not ("prtr" or "mntr" or "spac" or "scnr") || space is not ("RGB " or "CMYK" or "GRAY"))
            return null;

        try
        {
            var profile = new ColorProfile(bytes);
            return string.IsNullOrWhiteSpace(profile.Description) ? Strings.Format(nameof(Strings.SoftProofProfileFormat), space.Trim()) : profile.Description.Trim();
        }
        catch (Exception ex) when (ex is MagickException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// The proofed copy of <paramref name="source"/>, at its size and resolution. With the gamut
    /// warning on, pixels that move more than <see cref="GamutThreshold"/> on a relative colorimetric
    /// round trip through the output are painted <paramref name="warningColor"/>.
    /// </summary>
    public static BitmapSource Proof(BitmapSource source, SoftProofSettings settings, Color warningColor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(settings);

        var width = source.PixelWidth;
        var height = source.PixelHeight;
        var stride = width * 4;
        var original = new byte[checked(stride * height)];
        var bgra = source.Format == PixelFormats.Bgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        bgra.CopyPixels(original, stride, 0);
        cancellationToken.ThrowIfCancellationRequested();

        var display = settings.DisplayProfile is { Length: > 0 } custom ? new ColorProfile(custom) : ColorProfiles.SRGB;
        var output = new ColorProfile(settings.Profile);
        var proofed = RoundTrip(original, width, height, display, output,
            settings.Intent == SoftProofIntent.Perceptual ? RenderingIntent.Perceptual : RenderingIntent.Relative,
            settings.BlackPointCompensation);
        cancellationToken.ThrowIfCancellationRequested();

        if (settings.GamutWarning)
        {
            // Printable is judged on the colors themselves, so black point compensation, which moves
            // every shadow on purpose, stays out of it.
            var printable = settings is { Intent: SoftProofIntent.RelativeColorimetric, BlackPointCompensation: false }
                ? proofed
                : RoundTrip(original, width, height, display, output, RenderingIntent.Relative, blackPointCompensation: false);
            cancellationToken.ThrowIfCancellationRequested();
            MarkOutOfGamut(original, printable, proofed, warningColor);
        }

        // The alpha channel is the picture's own; only its colors are proofed.
        for (var i = 3; i < original.Length; i += 4)
            proofed[i] = original[i];

        var result = BitmapSource.Create(width, height, source.DpiX, source.DpiY, PixelFormats.Bgra32, null, proofed, stride);
        result.Freeze();
        return result;
    }

    private static byte[] RoundTrip(
        byte[] bgra, int width, int height, ColorProfile display, ColorProfile output, RenderingIntent intent, bool blackPointCompensation)
    {
        using var image = new MagickImage(bgra, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.BGRA));
        image.Alpha(AlphaAction.Off);
        image.RenderingIntent = intent;
        image.BlackPointCompensation = blackPointCompensation;
        image.TransformColorSpace(display, output);
        image.RenderingIntent = RenderingIntent.Relative;
        image.BlackPointCompensation = false;
        image.TransformColorSpace(output, display);
        image.Depth = 8;
        using var pixels = image.GetPixels();
        var rgb = pixels.ToByteArray(PixelMapping.BGR) ?? throw new InvalidOperationException(Strings.SoftProofNoPixels);
        var result = new byte[bgra.Length];
        for (int from = 0, to = 0; to < result.Length; from += 3, to += 4)
        {
            result[to] = rgb[from];
            result[to + 1] = rgb[from + 1];
            result[to + 2] = rgb[from + 2];
            result[to + 3] = 255;
        }

        return result;
    }

    private static void MarkOutOfGamut(byte[] original, byte[] printable, byte[] proofed, Color warningColor)
    {
        var limit = GamutThreshold * GamutThreshold;
        for (var i = 0; i < original.Length; i += 4)
        {
            var (l1, a1, b1) = ToLab(original[i + 2], original[i + 1], original[i]);
            var (l2, a2, b2) = ToLab(printable[i + 2], printable[i + 1], printable[i]);
            var dl = l1 - l2;
            var da = a1 - a2;
            var db = b1 - b2;
            if (dl * dl + da * da + db * db <= limit)
                continue;

            proofed[i] = warningColor.B;
            proofed[i + 1] = warningColor.G;
            proofed[i + 2] = warningColor.R;
        }
    }

    private static readonly double[] Linear = BuildLinear();

    private static double[] BuildLinear()
    {
        var table = new double[256];
        for (var i = 0; i < table.Length; i++)
        {
            var c = i / 255.0;
            table[i] = c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return table;
    }

    // sRGB to CIELAB with a D65 white (IEC 61966-2-1, CIE 15). Used only to measure how far a color moved.
    internal static (double L, double A, double B) ToLab(byte red, byte green, byte blue)
    {
        var r = Linear[red];
        var g = Linear[green];
        var b = Linear[blue];
        var x = (0.4124564 * r + 0.3575761 * g + 0.1804375 * b) / 0.95047;
        var y = 0.2126729 * r + 0.7151522 * g + 0.0721750 * b;
        var z = (0.0193339 * r + 0.1191920 * g + 0.9503041 * b) / 1.08883;
        var fx = LabF(x);
        var fy = LabF(y);
        var fz = LabF(z);
        return (116 * fy - 16, 500 * (fx - fy), 200 * (fy - fz));
    }

    private static double LabF(double t)
        => t > 216.0 / 24389 ? Math.Cbrt(t) : (24389.0 / 27 * t + 16) / 116;
}
