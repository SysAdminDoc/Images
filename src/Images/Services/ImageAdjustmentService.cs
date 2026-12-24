using System.Globalization;
using System.IO;
using System.Windows.Media.Imaging;
using ImageMagick;

namespace Images.Services;

public sealed record ImageAdjustmentPlan(
    double BlackPoint,
    double WhitePoint,
    double Gamma,
    double Curve,
    double Hue,
    double Saturation,
    double Lightness)
{
    public static ImageAdjustmentPlan Default { get; } = new(0, 100, 1, 0, 0, 100, 100);

    public bool IsIdentity =>
        Near(BlackPoint, 0) &&
        Near(WhitePoint, 100) &&
        Near(Gamma, 1) &&
        Near(Curve, 0) &&
        Near(Hue, 0) &&
        Near(Saturation, 100) &&
        Near(Lightness, 100);

    public string Label => IsIdentity
        ? "Adjust"
        : $"Adjust levels/HSL ({Summary})";

    public string Summary
    {
        get
        {
            var parts = new List<string>(7);
            if (!Near(BlackPoint, 0)) parts.Add($"black {BlackPoint:0.#}%");
            if (!Near(WhitePoint, 100)) parts.Add($"white {WhitePoint:0.#}%");
            if (!Near(Gamma, 1)) parts.Add($"gamma {Gamma:0.##}");
            if (!Near(Curve, 0)) parts.Add($"curve {Curve:+0.#;-0.#;0}");
            if (!Near(Hue, 0)) parts.Add($"hue {Hue:+0.#;-0.#;0} deg");
            if (!Near(Saturation, 100)) parts.Add($"sat {Saturation:0.#}%");
            if (!Near(Lightness, 100)) parts.Add($"light {Lightness:0.#}%");
            return parts.Count == 0 ? "no changes" : string.Join(", ", parts);
        }
    }

    public IReadOnlyDictionary<string, string> ToEditParameters()
        => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["blackPoint"] = BlackPoint.ToString("0.###", CultureInfo.InvariantCulture),
            ["whitePoint"] = WhitePoint.ToString("0.###", CultureInfo.InvariantCulture),
            ["gamma"] = Gamma.ToString("0.###", CultureInfo.InvariantCulture),
            ["curve"] = Curve.ToString("0.###", CultureInfo.InvariantCulture),
            ["hue"] = Hue.ToString("0.###", CultureInfo.InvariantCulture),
            ["saturation"] = Saturation.ToString("0.###", CultureInfo.InvariantCulture),
            ["lightness"] = Lightness.ToString("0.###", CultureInfo.InvariantCulture)
        };

    private static bool Near(double left, double right)
        => Math.Abs(left - right) < 0.001;
}

public enum RawWhiteBalance
{
    AsShot,
    Auto
}

/// <summary>
/// How a camera RAW is developed: white balance, exposure and tone, worked out from the sensor
/// data. Stored as the "develop" step of the edit stack. <see cref="StoredVersion"/> is written
/// with it, so a later version can add fields and still read the steps saved by this one.
/// </summary>
public sealed record RawDevelopPlan(
    RawWhiteBalance WhiteBalance,
    double Temperature,
    double Tint,
    double Exposure,
    double Highlights,
    double Shadows)
{
    public const int StoredVersion = 1;

    public static RawDevelopPlan Default { get; } = new(RawWhiteBalance.AsShot, 0, 0, 0, 0, 0);

    public bool IsIdentity =>
        WhiteBalance == RawWhiteBalance.AsShot &&
        Near(Temperature, 0) &&
        Near(Tint, 0) &&
        Near(Exposure, 0) &&
        Near(Highlights, 0) &&
        Near(Shadows, 0);

    public string Label => $"RAW develop ({Summary})";

    public string Summary
    {
        get
        {
            var parts = new List<string>(6);
            if (WhiteBalance == RawWhiteBalance.Auto) parts.Add("auto white balance");
            if (!Near(Temperature, 0)) parts.Add($"temperature {Temperature:+0;-0;0}");
            if (!Near(Tint, 0)) parts.Add($"tint {Tint:+0;-0;0}");
            if (!Near(Exposure, 0)) parts.Add($"exposure {Exposure:+0.0#;-0.0#;0} EV");
            if (!Near(Highlights, 0)) parts.Add($"highlights {Highlights:+0;-0;0}");
            if (!Near(Shadows, 0)) parts.Add($"shadows {Shadows:+0;-0;0}");
            return parts.Count == 0 ? "as shot" : string.Join(", ", parts);
        }
    }

    public IReadOnlyDictionary<string, string> ToEditParameters()
        => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["version"] = StoredVersion.ToString(CultureInfo.InvariantCulture),
            ["whiteBalance"] = WhiteBalance == RawWhiteBalance.Auto ? "auto" : "as-shot",
            ["temperature"] = Temperature.ToString("0.###", CultureInfo.InvariantCulture),
            ["tint"] = Tint.ToString("0.###", CultureInfo.InvariantCulture),
            ["exposure"] = Exposure.ToString("0.###", CultureInfo.InvariantCulture),
            ["highlights"] = Highlights.ToString("0.###", CultureInfo.InvariantCulture),
            ["shadows"] = Shadows.ToString("0.###", CultureInfo.InvariantCulture)
        };

    private static bool Near(double left, double right)
        => Math.Abs(left - right) < 0.001;
}

/// <summary>
/// The develop step's arithmetic, in linear light where 1 is white: white balance and exposure
/// are gains on each channel, highlights and shadows a curve on brightness that keeps the
/// colour. Nothing is clipped here, so detail above white can still be brought back.
/// </summary>
public readonly struct RawDevelopTone
{
    // Highlights and shadows move brightness by up to this many stops, in log2 space where white
    // is 0 and middle grey about -2.5. The weights are smooth steps that are wide enough for the
    // curve to keep rising: brighter in stays brighter out at any slider setting.
    private const double ToneStops = 1.5;
    private const double ShadowCenter = -3.5, ShadowWidth = 0.7;
    private const double HighlightCenter = -1.0, HighlightWidth = 0.6;

    private readonly float _red, _green, _blue;
    private readonly double _highlights, _shadows;

    public RawDevelopTone(RawDevelopPlan plan, double baselineGain)
    {
        var normalized = ImageAdjustmentService.Normalize(plan);
        var (red, green, blue) = ImageAdjustmentService.WhiteBalanceGains(normalized.Temperature, normalized.Tint);
        var gain = baselineGain * Math.Pow(2, normalized.Exposure);
        _red = (float)(red * gain);
        _green = (float)(green * gain);
        _blue = (float)(blue * gain);
        _highlights = normalized.Highlights / 100 * ToneStops;
        _shadows = normalized.Shadows / 100 * ToneStops;
    }

    public bool ChangesTone => _highlights != 0 || _shadows != 0;

    public void Apply(ref float red, ref float green, ref float blue)
    {
        red *= _red;
        green *= _green;
        blue *= _blue;
        if (!ChangesTone)
            return;

        var luminance = 0.2126 * red + 0.7152 * green + 0.0722 * blue;
        if (luminance <= 1e-7)
            return;

        var stops = Math.Log2(luminance);
        var shadowWeight = 1 / (1 + Math.Exp((stops - ShadowCenter) / ShadowWidth));
        var highlightWeight = 1 / (1 + Math.Exp(-(stops - HighlightCenter) / HighlightWidth));
        var scale = (float)Math.Pow(2, _shadows * shadowWeight + _highlights * highlightWeight);
        red *= scale;
        green *= scale;
        blue *= scale;
    }
}

public static class ImageAdjustmentService
{
    // The white sRGB is built on, as a colour temperature on the Planckian locus.
    private const double ReferenceKelvin = 6504;

    public static RawDevelopPlan Normalize(RawDevelopPlan plan)
        => new(
            plan.WhiteBalance,
            Math.Clamp(plan.Temperature, -100, 100),
            Math.Clamp(plan.Tint, -100, 100),
            Math.Clamp(plan.Exposure, -3, 3),
            Math.Clamp(plan.Highlights, -100, 100),
            Math.Clamp(plan.Shadows, -100, 100));

    public static RawDevelopPlan DevelopFromParameters(IReadOnlyDictionary<string, string> parameters)
        => Normalize(new RawDevelopPlan(
            parameters.TryGetValue("whiteBalance", out var whiteBalance) &&
            string.Equals(whiteBalance?.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
                ? RawWhiteBalance.Auto
                : RawWhiteBalance.AsShot,
            ParseDouble(parameters, "temperature", 0),
            ParseDouble(parameters, "tint", 0),
            ParseDouble(parameters, "exposure", 0),
            ParseDouble(parameters, "highlights", 0),
            ParseDouble(parameters, "shadows", 0)));

    /// <summary>
    /// Channel gains for a warmer or cooler, greener or more magenta picture, relative to the
    /// white balance it was decoded with. Temperature +100 treats the light as about 13,000 K
    /// rather than 6,500 K and -100 as about 3,250 K (an octave of mired each way); tint moves
    /// green by up to half a stop. The gains keep the brightness of white.
    /// </summary>
    public static (double Red, double Green, double Blue) WhiteBalanceGains(double temperature, double tint)
    {
        var referenceMired = 1e6 / ReferenceKelvin;
        var kelvin = Math.Clamp(1e6 / (referenceMired * Math.Pow(2, -temperature / 100)), 1667, 25000);
        var reference = PlanckianWhite(ReferenceKelvin);
        var light = PlanckianWhite(kelvin);
        var red = reference.Red / light.Red;
        var green = reference.Green / light.Green * Math.Pow(2, -tint / 200);
        var blue = reference.Blue / light.Blue;
        var white = 0.2126 * red + 0.7152 * green + 0.0722 * blue;
        return (red / white, green / white, blue / white);
    }

    // Kim et al.'s cubic fit of the Planckian locus (1,667 K to 25,000 K), then XYZ to linear sRGB.
    private static (double Red, double Green, double Blue) PlanckianWhite(double kelvin)
    {
        var t = kelvin;
        var x = t <= 4000
            ? -0.2661239e9 / (t * t * t) - 0.2343589e6 / (t * t) + 0.8776956e3 / t + 0.179910
            : -3.0258469e9 / (t * t * t) + 2.1070379e6 / (t * t) + 0.2226347e3 / t + 0.240390;
        var y = t <= 2222
            ? -1.1063814 * x * x * x - 1.34811020 * x * x + 2.18555832 * x - 0.20219683
            : t <= 4000
                ? -0.9549476 * x * x * x - 1.37418593 * x * x + 2.09137015 * x - 0.16748867
                : 3.0817580 * x * x * x - 5.87338670 * x * x + 3.75112997 * x - 0.37001483;
        var bigX = x / y;
        var bigZ = (1 - x - y) / y;
        return (
            3.2404542 * bigX - 1.5371385 - 0.4985314 * bigZ,
            -0.9692660 * bigX + 1.8760108 + 0.0415560 * bigZ,
            0.0556434 * bigX - 0.2040259 + 1.0572252 * bigZ);
    }


    public static ImageAdjustmentPlan Normalize(ImageAdjustmentPlan plan)
    {
        var black = Math.Clamp(plan.BlackPoint, 0, 99);
        var white = Math.Clamp(plan.WhitePoint, 1, 100);
        if (white <= black)
            white = Math.Min(100, black + 1);

        return new ImageAdjustmentPlan(
            black,
            white,
            Math.Clamp(plan.Gamma, 0.1, 5),
            Math.Clamp(plan.Curve, -50, 50),
            Math.Clamp(plan.Hue, -180, 180),
            Math.Clamp(plan.Saturation, 0, 200),
            Math.Clamp(plan.Lightness, 0, 200));
    }

    public static ImageAdjustmentPlan FromParameters(IReadOnlyDictionary<string, string> parameters)
        => Normalize(new ImageAdjustmentPlan(
            ParseDouble(parameters, "blackPoint", 0),
            ParseDouble(parameters, "whitePoint", 100),
            ParseDouble(parameters, "gamma", 1),
            ParseDouble(parameters, "curve", 0),
            ParseDouble(parameters, "hue", 0),
            ParseDouble(parameters, "saturation", 100),
            ParseDouble(parameters, "lightness", 100)));

    public static void Apply(MagickImage image, ImageAdjustmentPlan plan)
    {
        ArgumentNullException.ThrowIfNull(image);
        var normalized = Normalize(plan);

        if (!CloseTo(normalized.BlackPoint, 0) || !CloseTo(normalized.WhitePoint, 100) || !CloseTo(normalized.Gamma, 1))
        {
            image.Level(
                new Percentage(normalized.BlackPoint),
                new Percentage(normalized.WhitePoint),
                normalized.Gamma);
        }

        if (!CloseTo(normalized.Curve, 0))
        {
            var contrast = Math.Abs(normalized.Curve) / 5.0;
            var midpoint = new Percentage(50);
            if (normalized.Curve > 0)
                image.SigmoidalContrast(contrast, midpoint);
            else
                image.InverseSigmoidalContrast(contrast, midpoint);
        }

        if (!CloseTo(normalized.Hue, 0) || !CloseTo(normalized.Saturation, 100) || !CloseTo(normalized.Lightness, 100))
        {
            var huePercent = Math.Clamp(100 + normalized.Hue / 180.0 * 100.0, 0, 200);
            image.Modulate(
                new Percentage(normalized.Lightness),
                new Percentage(normalized.Saturation),
                new Percentage(huePercent));
        }
    }

    public static BitmapSource CreatePreview(string imagePath, ImageAdjustmentPlan plan, int maxEdge = 820)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
            throw new ArgumentException("An image path is required.", nameof(imagePath));

        using var image = MagickSafeReader.Read(imagePath);
        image.AutoOrient();
        if (maxEdge > 0)
        {
            image.Resize(new MagickGeometry((uint)maxEdge, (uint)maxEdge)
            {
                Greater = true
            });
        }

        Apply(image, plan);
        return ToBitmapSource(image);
    }

    private static BitmapSource ToBitmapSource(MagickImage image)
    {
        var bytes = image.ToByteArray(MagickFormat.Png);
        using var stream = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static double ParseDouble(IReadOnlyDictionary<string, string> parameters, string key, double fallback)
        => parameters.TryGetValue(key, out var value) &&
           double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;

    private static bool CloseTo(double left, double right)
        => Math.Abs(left - right) < 0.001;
}
