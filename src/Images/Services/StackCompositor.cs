using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

/// <summary>One decoded page of a stack, in the file's own units (0 to 255 or 0 to 65535).</summary>
public sealed record StackPlane(int Width, int Height, float[] Values, int Limit);

/// <summary>
/// Blends a stack's enabled channels at one Z slice and time point in false colour: each channel's
/// values are stretched between the chosen darkest and brightest values, tinted with its colour and
/// added together.
/// </summary>
public static class StackCompositor
{
    public static StackPlane ReadPlane(string tiffPath, int page)
    {
        var settings = new MagickReadSettings { FrameIndex = (uint)page, FrameCount = 1 };
        using var image = new MagickImage(tiffPath, settings);
        var width = (int)image.Width;
        var height = (int)image.Height;
        var channels = (int)image.ChannelCount;
        var limit = image.Depth <= 8 ? 255 : 65535;
        var scale = limit / (float)Quantum.Max;
        var pixels = image.GetPixelsUnsafe().ToArray() ?? [];
        var values = new float[width * height];
        for (var i = 0; i < values.Length && i * channels < pixels.Length; i++)
            values[i] = pixels[i * channels] * scale;

        return new StackPlane(width, height, values, limit);
    }

    /// <summary>The darkest and brightest values across the planes, for the first view of a stack.</summary>
    public static (double Min, double Max) MeasureRange(IEnumerable<StackPlane> planes)
    {
        var min = double.MaxValue;
        var max = double.MinValue;
        foreach (var plane in planes)
        {
            foreach (var value in plane.Values)
            {
                if (value < min) min = value;
                if (value > max) max = value;
            }
        }

        return min > max ? (0, 0) : (min, max);
    }

    public static BitmapSource Render(IReadOnlyList<(StackPlane Plane, Color Color)> layers, double darkest, double brightest)
    {
        if (layers.Count == 0)
            throw new ArgumentException(Strings.StackChannelRequired, nameof(layers));

        var width = layers[0].Plane.Width;
        var height = layers[0].Plane.Height;
        var span = Math.Max(brightest - darkest, 1e-6);
        var red = new float[width * height];
        var green = new float[width * height];
        var blue = new float[width * height];
        foreach (var (plane, color) in layers)
        {
            if (plane.Width != width || plane.Height != height)
                continue;

            for (var i = 0; i < red.Length; i++)
            {
                var level = (float)Math.Clamp((plane.Values[i] - darkest) / span, 0, 1);
                red[i] += level * color.R;
                green[i] += level * color.G;
                blue[i] += level * color.B;
            }
        }

        var stride = width * 4;
        var bytes = new byte[stride * height];
        for (var i = 0; i < red.Length; i++)
        {
            bytes[i * 4] = (byte)Math.Min(255, MathF.Round(blue[i]));
            bytes[i * 4 + 1] = (byte)Math.Min(255, MathF.Round(green[i]));
            bytes[i * 4 + 2] = (byte)Math.Min(255, MathF.Round(red[i]));
            bytes[i * 4 + 3] = 255;
        }

        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, bytes, stride);
        bitmap.Freeze();
        return bitmap;
    }
}
