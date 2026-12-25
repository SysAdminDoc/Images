using System.Globalization;
using System.IO;
using System.Text.Json;
using ImageMagick;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public enum ToneMapOperator
{
    Reinhard,
    Hable,
    Aces
}

/// <summary>How a picture was brought into SDR, which the Details panel shows as a chip.</summary>
public enum ToneMapping
{
    None,
    Curve,
    View
}

/// <summary>Which screen the OpenColorIO view is baked for.</summary>
public enum OcioDisplay
{
    Automatic,
    Srgb,
    DisplayP3
}

/// <summary>Which mapping an EXR, Radiance HDR or PFM picture gets: the curve, or the staged OpenColorIO view for one screen.</summary>
public enum ToneMapView : byte
{
    Curve = 0,
    Srgb = 1,
    DisplayP3 = 2
}

/// <summary>
/// How an HDR picture is brought to the screen. The viewer works it out from its settings and its
/// monitor, and it goes along with a read so the decode host maps the picture the same way.
/// </summary>
public readonly record struct ToneMapChoice(ToneMapOperator Operator, ToneMapView View);

/// <summary>
/// Maps scene-linear/high-bit-depth pixels into the SDR range before BGRA8 quantization.
/// The Magick.NET HDRI build is required so samples above <see cref="Quantum.Max"/> survive decode.
/// </summary>
public static class ToneMapService
{
    private static readonly HashSet<string> CandidateExtensions = new(
        SupportedImageFormats.RawExtensions.Concat(
        [".exr", ".hdr", ".pfm", ".avif", ".heic", ".heif", ".hif", ".jxl", ".tif", ".tiff"]),
        StringComparer.OrdinalIgnoreCase);

    private static readonly Lazy<OcioViewTransform?> BundledView = new(() => LoadBundledView(null));
    private static readonly Lazy<OcioViewTransform?> BundledP3View = new(() => LoadBundledView(OcioViewTransform.DisplayP3Display));
    private static volatile bool _viewTransformEnabled;
    private static volatile OcioDisplay _viewDisplay;
    private static volatile bool _viewOverridden;
    private static OcioViewTransform? _viewOverride;

    /// <summary>
    /// Settings: show EXR, HDR and PFM pictures through the staged OpenColorIO view instead of the
    /// tone-map curve. Off by default; while off, nothing here changes what is drawn or said.
    /// </summary>
    public static bool ViewTransformEnabled
    {
        get => _viewTransformEnabled;
        set => _viewTransformEnabled = value;
    }

    /// <summary>
    /// Settings: the screen the view is for. Automatic takes Display P3 when the monitor's profile has
    /// P3 primaries and Windows' Advanced Color is off, so the app itself targets that profile, and
    /// sRGB otherwise.
    /// </summary>
    public static OcioDisplay ViewDisplay
    {
        get => _viewDisplay;
        set => _viewDisplay = value;
    }

    /// <summary>
    /// The view staged beside the app by scripts/Prepare-OcioLuts.ps1 for the current display, or
    /// null. A bundle without a Display P3 view gives its sRGB one.
    /// </summary>
    public static OcioViewTransform? ViewTransform
        => _viewOverridden
            ? _viewOverride
            : UsesDisplayP3(DisplayColorService.Current) ? BundledP3View.Value ?? BundledView.Value : BundledView.Value;

    /// <summary>True when the view should be the Display P3 one on <paramref name="display"/>.</summary>
    internal static bool UsesDisplayP3(DisplayColorState display) => ViewDisplay switch
    {
        OcioDisplay.DisplayP3 => true,
        OcioDisplay.Srgb => false,
        _ => display.AdvancedColorKnown && !display.AdvancedColorEnabled && display.IsDisplayP3Profile,
    };

    /// <summary>The mapping the settings and the monitor ask for right now.</summary>
    public static ToneMapView CurrentView
        => !ViewTransformEnabled ? ToneMapView.Curve
            : UsesDisplayP3(DisplayColorService.Current) ? ToneMapView.DisplayP3
            : ToneMapView.Srgb;

    // A bundle without a Display P3 view gives its sRGB one, as ViewTransform does.
    private static OcioViewTransform? ViewFor(ToneMapView view) => view switch
    {
        ToneMapView.Curve => null,
        _ when _viewOverridden => _viewOverride,
        ToneMapView.DisplayP3 => BundledP3View.Value ?? BundledView.Value,
        _ => BundledView.Value,
    };

    /// <summary>
    /// Names how <paramref name="choice"/> maps a picture of this type, for cache keys: the view
    /// with its display and table size, or the curve's operator.
    /// </summary>
    internal static string KeyFor(string extension, ToneMapChoice choice)
        => IsSceneLinearExtension(extension) && ViewFor(choice.View) is { } view
            ? $"view:{view.Display}|{view.View}|{view.Size}"
            : $"curve:{choice.Operator}";

    public static OcioDisplay ParseDisplay(string? value)
        => Enum.TryParse<OcioDisplay>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : OcioDisplay.Automatic;

    /// <summary>True when the picture is scene-linear by format: EXR, Radiance HDR or PFM.</summary>
    public static bool IsSceneLinearExtension(string extension)
        => NormalizeExtension(extension).ToLowerInvariant() is ".exr" or ".hdr" or ".pfm";

    /// <summary>True when <see cref="ApplyIfNeeded"/> maps a picture of this type through the view.</summary>
    public static bool UsesViewTransform(string extension)
        => ViewTransformEnabled && IsSceneLinearExtension(extension) && ViewTransform is not null;

    internal static void OverrideViewTransformForTests(OcioViewTransform? view)
    {
        _viewOverride = view;
        _viewOverridden = true;
    }

    internal static void ResetViewTransformForTests()
    {
        _viewOverridden = false;
        _viewOverride = null;
    }

    public static bool IsCandidateExtension(string extension)
        => CandidateExtensions.Contains(NormalizeExtension(extension));

    public static ToneMapOperator ParseOperator(string? value)
        => Enum.TryParse<ToneMapOperator>(value, ignoreCase: true, out var parsed)
            ? parsed
            : ToneMapOperator.Reinhard;

    public static bool ShouldProbe(ReadOnlySpan<byte> bytes, string extension)
    {
        var normalized = NormalizeExtension(extension);
        if (normalized.Equals(".png", StringComparison.OrdinalIgnoreCase))
        {
            // PNG IHDR byte 8 is the sample bit depth. Animation probing has already run before
            // this check, so an ordinary 8-bit PNG keeps the WIC fast path without a second decode.
            return bytes.Length > 24 &&
                   bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
                   bytes[24] > 8;
        }

        if (HeifBitDepth.IsHeifExtension(normalized))
        {
            // The Windows codec draws an 8-bit HEIF or AVIF itself, so only a deeper file, or one
            // whose depth can't be read, goes through the bundled decoder to look for HDR.
            return HeifBitDepth.Read(bytes) is not { } depth || depth > 8;
        }

        return CandidateExtensions.Contains(normalized);
    }

    /// <summary>
    /// True when the Windows codec may decode the file first. HDR candidates skip it, because its
    /// SDR surface can quantize extended samples, except an HEIF or AVIF that declares 8 bits.
    /// </summary>
    public static bool AllowsWindowsCodecFirst(ReadOnlySpan<byte> header, string extension)
    {
        var normalized = NormalizeExtension(extension);
        if (!CandidateExtensions.Contains(normalized))
            return true;
        return HeifBitDepth.IsHeifExtension(normalized) && HeifBitDepth.Read(header) is <= 8;
    }

    public static bool IsHdrClass(IMagickImage<float> image, string extension)
    {
        ArgumentNullException.ThrowIfNull(image);
        var normalized = NormalizeExtension(extension);
        return image.Depth > 8 ||
               normalized is ".exr" or ".hdr" or ".pfm" ||
               SupportedImageFormats.RawExtensions.Contains(normalized, StringComparer.OrdinalIgnoreCase);
    }

    public static bool ApplyIfNeeded(
        IMagickImage<float> image,
        string extension,
        ToneMapOperator toneMapOperator = ToneMapOperator.Reinhard)
        => ApplyIfNeeded(image, extension, new ToneMapChoice(toneMapOperator, CurrentView));

    /// <summary>
    /// Maps an HDR-class picture the way <paramref name="choice"/> says. <paramref name="shrink"/>,
    /// when given, runs after the whole picture has been measured and before the per-pixel work, so
    /// a thumbnail gets the full picture's curve without mapping every one of its pixels.
    /// </summary>
    public static bool ApplyIfNeeded(
        IMagickImage<float> image,
        string extension,
        ToneMapChoice choice,
        Action<IMagickImage<float>>? shrink = null)
    {
        if (!IsHdrClass(image, extension))
            return false;

        // Only an EXR says what its primaries are; the reader labels it from the file's header.
        var chromaticities = NormalizeExtension(extension).Equals(".exr", StringComparison.OrdinalIgnoreCase)
            ? SceneChromaticities.FromImage(image)
            : null;
        if (IsSceneLinearExtension(extension) && ViewFor(choice.View) is { } view)
        {
            shrink?.Invoke(image);
            ApplyView(image, view, view.MatrixFor(chromaticities));
            if (view.OutputIsDisplayP3)
            {
                // Tagged, the Display P3 result goes on to the monitor's profile like any wide-gamut file.
                image.SetProfile(new ColorProfile(IccMatrixProfile.DisplayP3));
                SceneChromaticities.Apply(image, SceneChromaticities.DisplayP3);
            }
            else
            {
                LabelRec709(image, chromaticities);
            }
            return true;
        }

        // The curve works on Rec.709 primaries, so an EXR in ACES, P3 or Rec.2020 is moved there first.
        if (chromaticities is not null && !SceneChromaticities.Same(chromaticities, SceneChromaticities.Rec709) &&
            SceneChromaticities.Conversion(chromaticities, SceneChromaticities.Rec709) is { } toRec709)
        {
            ConvertPrimaries(image, toRec709);
        }
        LabelRec709(image, chromaticities);

        var statistics = image.Statistics(Channels.RGB).Composite();
        var whitePoint = Math.Max(1d, statistics.Maximum / Quantum.Max);
        shrink?.Invoke(image);
        image.Fx(BuildExpression(choice.Operator, whitePoint), Channels.RGB);
        image.Depth = 8;
        image.ColorSpace = ColorSpace.sRGB;
        return true;
    }

    /// <summary>
    /// Replaces the picture with its view-transformed pixels. The cube's output is already encoded
    /// for an sRGB display, so the pixels go back in labelled sRGB rather than being converted.
    /// A gray picture feeds its one channel to all three and comes back as RGB.
    /// </summary>
    private static void ApplyView(IMagickImage<float> image, OcioViewTransform view, float[] sceneToAcesCg)
    {
        var width = checked((int)image.Width);
        var height = checked((int)image.Height);
        float[] source;
        int channels, red, green, blue, alpha;
        using (var pixels = image.GetPixelsUnsafe())
        {
            source = pixels.ToArray() ?? throw new InvalidOperationException("The picture has no pixels to map.");
            channels = checked((int)pixels.Channels);
            red = ChannelIndex(pixels, PixelChannel.Red);
            green = ChannelIndex(pixels, PixelChannel.Green);
            blue = ChannelIndex(pixels, PixelChannel.Blue);
            alpha = image.HasAlpha ? ChannelIndex(pixels, PixelChannel.Alpha) : -1;
        }

        if (red < 0)
            throw new InvalidOperationException("The picture has no colour channel to map.");
        if (green < 0) green = red;
        if (blue < 0) blue = red;

        var outputChannels = alpha >= 0 ? 4 : 3;
        var output = new float[(long)width * height * outputChannels];
        var scale = 1f / Quantum.Max;
        Parallel.For(0, height, row =>
        {
            for (var x = 0; x < width; x++)
            {
                var from = ((long)row * width + x) * channels;
                var to = ((long)row * width + x) * outputChannels;
                var r = source[from + red] * scale;
                var g = source[from + green] * scale;
                var b = source[from + blue] * scale;
                view.Map(ref r, ref g, ref b, sceneToAcesCg);
                output[to] = r * Quantum.Max;
                output[to + 1] = g * Quantum.Max;
                output[to + 2] = b * Quantum.Max;
                if (alpha >= 0)
                    output[to + 3] = Math.Clamp(source[from + alpha], 0f, Quantum.Max);
            }
        });

        image.ReadPixels(output, new PixelReadSettings(
            (uint)width,
            (uint)height,
            StorageType.Quantum,
            alpha >= 0 ? PixelMapping.RGBA : PixelMapping.RGB));
        image.Depth = 8;
    }

    /// <summary>Multiplies every pixel by a 3 x 3 matrix in floating point, so highlights above 1 survive.</summary>
    private static void ConvertPrimaries(IMagickImage<float> image, float[] m)
    {
        using var pixels = image.GetPixelsUnsafe();
        var red = ChannelIndex(pixels, PixelChannel.Red);
        var green = ChannelIndex(pixels, PixelChannel.Green);
        var blue = ChannelIndex(pixels, PixelChannel.Blue);
        // A gray picture has no primaries to convert.
        if (red < 0 || green < 0 || blue < 0)
            return;

        var values = pixels.ToArray() ?? throw new InvalidOperationException("The picture has no pixels to convert.");
        var channels = checked((int)pixels.Channels);
        var count = values.Length / channels;
        Parallel.For(0, count, pixel =>
        {
            var at = (long)pixel * channels;
            var r = values[at + red];
            var g = values[at + green];
            var b = values[at + blue];
            values[at + red] = m[0] * r + m[1] * g + m[2] * b;
            values[at + green] = m[3] * r + m[4] * g + m[5] * b;
            values[at + blue] = m[6] * r + m[7] * g + m[8] * b;
        });
        pixels.SetPixels(values);
    }

    // After either mapping the pixels are display sRGB, so an EXR's own primaries no longer describe them.
    private static void LabelRec709(IMagickImage<float> image, float[]? chromaticities)
    {
        if (chromaticities is not null)
            SceneChromaticities.Apply(image, SceneChromaticities.Rec709);
    }

    private static int ChannelIndex(IUnsafePixelCollection<float> pixels, PixelChannel channel)
        => pixels.GetChannelIndex(channel) is { } index ? checked((int)index) : -1;

    private static OcioViewTransform? LoadBundledView(string? display)
    {
        var folder = Path.Combine(AppContext.BaseDirectory, OcioViewTransform.BundleFolder);
        try
        {
            return OcioViewTransform.TryLoad(folder, display);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            Log.Get(nameof(ToneMapService)).LogWarning(ex, "The OpenColorIO view in {Folder} could not be read; the tone-map curve is used", folder);
            return null;
        }
    }

    internal static void Apply(
        Span<float> samples,
        ToneMapOperator toneMapOperator = ToneMapOperator.Reinhard,
        float? whitePoint = null)
    {
        if (samples.IsEmpty)
            return;

        var white = Math.Max(1f, whitePoint ?? MaxFinite(samples));
        for (var i = 0; i < samples.Length; i++)
            samples[i] = MapSample(samples[i], toneMapOperator, white);
    }

    internal static float MapSample(float sample, ToneMapOperator toneMapOperator, float whitePoint)
    {
        if (!float.IsFinite(sample) || sample <= 0)
            return 0;

        var white = Math.Max(1f, whitePoint);
        var mapped = toneMapOperator switch
        {
            ToneMapOperator.Hable => Hable(sample) / Hable(white),
            ToneMapOperator.Aces => Aces(sample) / Aces(white),
            _ => sample * (1f + sample / (white * white)) / (1f + sample)
        };
        return Math.Clamp(mapped, 0f, 1f);
    }

    private static string BuildExpression(ToneMapOperator toneMapOperator, double whitePoint)
    {
        var white = whitePoint.ToString("R", CultureInfo.InvariantCulture);
        return toneMapOperator switch
        {
            ToneMapOperator.Hable =>
                $"min(1,max(0,(((u*(0.15*u+0.05)+0.004)/(u*(0.15*u+0.50)+0.06))-0.0666666667)/" +
                $"((({white}*(0.15*{white}+0.05)+0.004)/({white}*(0.15*{white}+0.50)+0.06))-0.0666666667)))",
            ToneMapOperator.Aces =>
                $"min(1,max(0,((u*(2.51*u+0.03))/(u*(2.43*u+0.59)+0.14))/" +
                $"(({white}*(2.51*{white}+0.03))/({white}*(2.43*{white}+0.59)+0.14))))",
            _ => $"min(1,max(0,u*(1+u/({white}*{white}))/(1+u)))"
        };
    }

    private static float MaxFinite(ReadOnlySpan<float> samples)
    {
        var maximum = 1f;
        foreach (var sample in samples)
        {
            if (float.IsFinite(sample))
                maximum = Math.Max(maximum, sample);
        }
        return maximum;
    }

    private static float Hable(float value)
        => ((value * (0.15f * value + 0.05f) + 0.004f) /
            (value * (0.15f * value + 0.50f) + 0.06f)) - 0.06666667f;

    private static float Aces(float value)
        => (value * (2.51f * value + 0.03f)) /
           (value * (2.43f * value + 0.59f) + 0.14f);

    private static string NormalizeExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return string.Empty;
        return extension.StartsWith(".", StringComparison.Ordinal) ? extension : "." + extension;
    }
}
