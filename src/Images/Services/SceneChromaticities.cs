using System.Buffers.Binary;
using System.IO;
using ImageMagick;

namespace Images.Services;

/// <summary>
/// The primaries and white point of a scene-linear picture, as eight numbers: red x and y, green,
/// blue, then white. OpenEXR stores them in the optional "chromaticities" header attribute and a
/// file without it is Rec.709 with a D65 white. ImageMagick doesn't read the attribute, so
/// <see cref="MagickSafeReader"/> reads it here and puts it on the decoded image.
/// </summary>
internal static class SceneChromaticities
{
    public const int Count = 8;

    /// <summary>Rec.709 and sRGB primaries, D65 white: what an EXR without the attribute holds.</summary>
    public static IReadOnlyList<float> Rec709 { get; } = [0.64f, 0.33f, 0.30f, 0.60f, 0.15f, 0.06f, 0.3127f, 0.3290f];

    /// <summary>ACES AP1 primaries with the ACES white: ACEScg, the view's working space.</summary>
    public static IReadOnlyList<float> AcesCg { get; } = [0.713f, 0.293f, 0.165f, 0.830f, 0.128f, 0.044f, 0.32168f, 0.33767f];

    /// <summary>Display P3: P3 primaries with a D65 white.</summary>
    public static IReadOnlyList<float> DisplayP3 { get; } = [0.680f, 0.320f, 0.265f, 0.690f, 0.150f, 0.060f, 0.3127f, 0.3290f];

    /// <summary>BT.2020 and BT.2100 primaries with a D65 white: what HDR pictures are mastered in.</summary>
    public static IReadOnlyList<float> Rec2020 { get; } = [0.708f, 0.292f, 0.170f, 0.797f, 0.131f, 0.046f, 0.3127f, 0.3290f];

    // The ICC profile connection space's white, D50, as ICC profiles store it.
    private static readonly double[] IccD50 = [0.9642, 1.0, 0.8249];

    private const uint ExrMagic = 20000630;
    private const long MaxHeaderBytes = 16L * 1024 * 1024;
    private const float Tolerance = 0.001f;

    // Bradford cone response, as ACES and the OpenColorIO studio config adapt white with it.
    private static readonly double[] Bradford = [0.8951, 0.2664, -0.1614, -0.7502, 1.7135, 0.0367, 0.0389, -0.0685, 1.0296];

    /// <summary>
    /// The chromaticities the first header of the OpenEXR file at the stream's position declares, or
    /// null when it declares none or isn't an OpenEXR file. The stream is put back where it was.
    /// </summary>
    public static float[]? ReadExr(Stream stream)
    {
        if (!stream.CanSeek)
            return null;

        var start = stream.Position;
        try
        {
            return ReadExrHeader(stream);
        }
        catch (EndOfStreamException)
        {
            return null;
        }
        finally
        {
            stream.Position = start;
        }
    }

    /// <summary>The chromaticities ImageMagick holds for the image, or null when none are set.</summary>
    public static float[]? FromImage(IMagickImage image)
    {
        var c = image.Chromaticity;
        float[] values =
        [
            (float)c.Red.X, (float)c.Red.Y, (float)c.Green.X, (float)c.Green.Y,
            (float)c.Blue.X, (float)c.Blue.Y, (float)c.White.X, (float)c.White.Y,
        ];
        return values.All(float.IsFinite) && values.Any(value => value != 0) ? values : null;
    }

    /// <summary>Labels the image with these chromaticities.</summary>
    public static void Apply(IMagickImage image, IReadOnlyList<float> values)
    {
        static PrimaryInfo Primary(float x, float y) => new(x, y, 1 - x - y);
        image.Chromaticity = new ChromaticityInfo(
            Primary(values[0], values[1]),
            Primary(values[2], values[3]),
            Primary(values[4], values[5]),
            Primary(values[6], values[7]));
    }

    /// <summary>True when both sets name the same space, to the precision files store them at.</summary>
    public static bool Same(IReadOnlyList<float> a, IReadOnlyList<float> b)
    {
        if (a.Count != Count || b.Count != Count)
            return false;
        for (var i = 0; i < Count; i++)
        {
            if (Math.Abs(a[i] - b[i]) > Tolerance)
                return false;
        }
        return true;
    }

    /// <summary>
    /// The row-major 3 x 3 matrix that takes linear RGB in the <paramref name="from"/> space to linear
    /// RGB in the <paramref name="to"/> space, adapting the white point with Bradford, or null when
    /// either set of numbers doesn't describe an RGB space.
    /// </summary>
    public static float[]? Conversion(IReadOnlyList<float> from, IReadOnlyList<float> to)
    {
        if (ToXyz(from) is not { } source || ToXyz(to) is not { } target || Invert(target) is not { } fromXyz)
            return null;

        var matrix = Multiply(fromXyz, Multiply(Adaptation(WhiteXyz(from), WhiteXyz(to)), source));
        return matrix.All(double.IsFinite) ? matrix.Select(value => (float)value).ToArray() : null;
    }

    /// <summary>
    /// RGB to XYZ for these primaries with the white adapted to the ICC D50 white by Bradford, row
    /// major: its columns are the red, green and blue colorants an ICC display profile stores.
    /// </summary>
    public static double[]? ToD50Xyz(IReadOnlyList<float> chromaticities)
        => ToXyz(chromaticities) is { } xyz ? Multiply(Adaptation(WhiteXyz(chromaticities), IccD50), xyz) : null;

    private static float[]? ReadExrHeader(Stream stream)
    {
        Span<byte> word = stackalloc byte[4];
        stream.ReadExactly(word);
        if (BinaryPrimitives.ReadUInt32LittleEndian(word) != ExrMagic)
            return null;
        stream.ReadExactly(word); // version and flags

        Span<byte> name = stackalloc byte[256];
        Span<byte> type = stackalloc byte[256];
        Span<byte> value = stackalloc byte[Count * 4];
        for (long read = 8; read < MaxHeaderBytes;)
        {
            var nameLength = ReadName(stream, name);
            if (nameLength <= 0)
                return null; // the end of the header, or a name too long to be one
            var typeLength = ReadName(stream, type);
            if (typeLength <= 0)
                return null;
            stream.ReadExactly(word);
            var size = BinaryPrimitives.ReadInt32LittleEndian(word);
            if (size < 0)
                return null;

            if (name[..nameLength].SequenceEqual("chromaticities"u8) && type[..typeLength].SequenceEqual("chromaticities"u8))
            {
                if (size != value.Length)
                    return null;
                stream.ReadExactly(value);
                var result = new float[Count];
                for (var i = 0; i < Count; i++)
                    result[i] = BinaryPrimitives.ReadSingleLittleEndian(value[(i * 4)..]);
                return result.All(float.IsFinite) ? result : null;
            }

            stream.Seek(size, SeekOrigin.Current);
            read += nameLength + typeLength + 2 + 4 + size;
        }

        return null;
    }

    private static int ReadName(Stream stream, Span<byte> buffer)
    {
        for (var i = 0; i < buffer.Length; i++)
        {
            var next = stream.ReadByte();
            if (next < 0)
                throw new EndOfStreamException();
            if (next == 0)
                return i;
            buffer[i] = (byte)next;
        }
        return -1;
    }

    // RGB to XYZ: each primary's column scaled so that RGB 1, 1, 1 lands on the white point (Y = 1).
    // Using x, y, 1 - x - y as the columns keeps a primary on the x axis, such as XYZ's red, valid.
    private static double[]? ToXyz(IReadOnlyList<float> c)
    {
        if (c.Count != Count || c.Any(value => !float.IsFinite(value)) || c[7] <= 0)
            return null;

        double[] primaries =
        [
            c[0], c[2], c[4],
            c[1], c[3], c[5],
            1 - c[0] - c[1], 1 - c[2] - c[3], 1 - c[4] - c[5],
        ];
        if (Invert(primaries) is not { } inverse)
            return null;

        var white = WhiteXyz(c);
        var scale = Transform(inverse, white);
        return
        [
            primaries[0] * scale[0], primaries[1] * scale[1], primaries[2] * scale[2],
            primaries[3] * scale[0], primaries[4] * scale[1], primaries[5] * scale[2],
            primaries[6] * scale[0], primaries[7] * scale[1], primaries[8] * scale[2],
        ];
    }

    private static double[] WhiteXyz(IReadOnlyList<float> c)
        => [c[6] / (double)c[7], 1, (1 - c[6] - c[7]) / (double)c[7]];

    private static double[] Adaptation(double[] fromWhite, double[] toWhite)
    {
        if (Math.Abs(fromWhite[0] - toWhite[0]) < 1e-6 && Math.Abs(fromWhite[2] - toWhite[2]) < 1e-6)
            return [1, 0, 0, 0, 1, 0, 0, 0, 1];

        var source = Transform(Bradford, fromWhite);
        var target = Transform(Bradford, toWhite);
        double[] gain = [target[0] / source[0], 0, 0, 0, target[1] / source[1], 0, 0, 0, target[2] / source[2]];
        return Multiply(Invert(Bradford)!, Multiply(gain, Bradford));
    }

    private static double[] Transform(double[] m, double[] v)
        => [m[0] * v[0] + m[1] * v[1] + m[2] * v[2], m[3] * v[0] + m[4] * v[1] + m[5] * v[2], m[6] * v[0] + m[7] * v[1] + m[8] * v[2]];

    private static double[] Multiply(double[] a, double[] b)
    {
        var result = new double[9];
        for (var row = 0; row < 3; row++)
        {
            for (var column = 0; column < 3; column++)
                result[row * 3 + column] = a[row * 3] * b[column] + a[row * 3 + 1] * b[3 + column] + a[row * 3 + 2] * b[6 + column];
        }
        return result;
    }

    private static double[]? Invert(double[] m)
    {
        var det = m[0] * (m[4] * m[8] - m[5] * m[7]) - m[1] * (m[3] * m[8] - m[5] * m[6]) + m[2] * (m[3] * m[7] - m[4] * m[6]);
        if (!double.IsFinite(det) || Math.Abs(det) < 1e-12)
            return null;
        var f = 1 / det;
        return
        [
            (m[4] * m[8] - m[5] * m[7]) * f, (m[2] * m[7] - m[1] * m[8]) * f, (m[1] * m[5] - m[2] * m[4]) * f,
            (m[5] * m[6] - m[3] * m[8]) * f, (m[0] * m[8] - m[2] * m[6]) * f, (m[2] * m[3] - m[0] * m[5]) * f,
            (m[3] * m[7] - m[4] * m[6]) * f, (m[1] * m[6] - m[0] * m[7]) * f, (m[0] * m[4] - m[1] * m[3]) * f,
        ];
    }
}
