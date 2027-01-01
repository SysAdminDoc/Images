using System.Buffers.Binary;
using System.Text;
using Images.Localization;

namespace Images.Services;

/// <summary>
/// Builds and reads the simplest kind of RGB display profile: three colorants and one tone curve.
/// The OpenColorIO Display P3 view's output is labelled with one built here, because neither
/// Windows nor Magick.NET ships a Display P3 profile, so color management can take it on to the
/// monitor like any tagged picture.
/// </summary>
internal static class IccMatrixProfile
{
    private const int HeaderBytes = 128;
    private const int CurvePoints = 1024;
    private const double PrimaryTolerance = 0.02;
    private static readonly Lazy<byte[]> DisplayP3Bytes = new(() => CreateWithSrgbCurve("Display P3", SceneChromaticities.DisplayP3));

    /// <summary>Display P3 as an ICC v2 profile: P3 primaries, a D65 white and the sRGB tone curve.</summary>
    public static byte[] DisplayP3 => DisplayP3Bytes.Value;

    /// <summary>
    /// True when the profile's red, green and blue colorants sit within 0.02 in x and y of these
    /// primaries' (D50 adapted, as profiles store them). A profile built from lookup tables alone has
    /// no colorants and is never a match.
    /// </summary>
    public static bool HasPrimaries(ReadOnlySpan<byte> profile, IReadOnlyList<float> chromaticities)
    {
        if (SceneChromaticities.ToD50Xyz(chromaticities) is not { } expected)
            return false;

        string[] signatures = ["rXYZ", "gXYZ", "bXYZ"];
        for (var i = 0; i < signatures.Length; i++)
        {
            if (ReadXyz(profile, signatures[i]) is not { } colorant)
                return false;
            var sum = colorant.X + colorant.Y + colorant.Z;
            var expectedSum = expected[i] + expected[3 + i] + expected[6 + i];
            if (sum <= 0 ||
                Math.Abs(colorant.X / sum - expected[i] / expectedSum) > PrimaryTolerance ||
                Math.Abs(colorant.Y / sum - expected[3 + i] / expectedSum) > PrimaryTolerance)
                return false;
        }
        return true;
    }

    /// <summary>An ICC v2 display profile with these primaries, adapted to D50 by Bradford, and the sRGB tone curve.</summary>
    internal static byte[] CreateWithSrgbCurve(string description, IReadOnlyList<float> chromaticities)
    {
        var m = SceneChromaticities.ToD50Xyz(chromaticities)
            ?? throw new ArgumentException(Strings.IccInvalidPrimaries, nameof(chromaticities));

        // The three tone curves share one block, as most matrix profiles do.
        byte[][] blocks =
        [
            TextDescription(description),
            Text("No copyright, use freely."),
            Xyz(0.9642, 1.0, 0.8249),
            Xyz(m[0], m[3], m[6]),
            Xyz(m[1], m[4], m[7]),
            Xyz(m[2], m[5], m[8]),
            SrgbCurve(),
        ];
        (string Signature, int Block)[] tags =
        [
            ("desc", 0), ("cprt", 1), ("wtpt", 2), ("rXYZ", 3), ("gXYZ", 4), ("bXYZ", 5), ("rTRC", 6), ("gTRC", 6), ("bTRC", 6),
        ];

        var offsets = new int[blocks.Length];
        var size = HeaderBytes + 4 + 12 * tags.Length;
        for (var i = 0; i < blocks.Length; i++)
        {
            offsets[i] = size;
            size += (blocks[i].Length + 3) & ~3;
        }

        var profile = new byte[size];
        var span = profile.AsSpan();
        BinaryPrimitives.WriteInt32BigEndian(span, size);
        BinaryPrimitives.WriteUInt32BigEndian(span[8..], 0x02100000);
        Signature(span[12..], "mntr");
        Signature(span[16..], "RGB ");
        Signature(span[20..], "XYZ ");
        ushort[] date = [2026, 12, 24, 0, 0, 0];
        for (var i = 0; i < date.Length; i++)
            BinaryPrimitives.WriteUInt16BigEndian(span[(24 + i * 2)..], date[i]);
        Signature(span[36..], "acsp");
        Fixed(span[68..], 0.9642);
        Fixed(span[72..], 1.0);
        Fixed(span[76..], 0.8249);

        BinaryPrimitives.WriteInt32BigEndian(span[HeaderBytes..], tags.Length);
        for (var i = 0; i < tags.Length; i++)
        {
            var entry = span[(HeaderBytes + 4 + i * 12)..];
            Signature(entry, tags[i].Signature);
            BinaryPrimitives.WriteInt32BigEndian(entry[4..], offsets[tags[i].Block]);
            BinaryPrimitives.WriteInt32BigEndian(entry[8..], blocks[tags[i].Block].Length);
        }
        for (var i = 0; i < blocks.Length; i++)
            blocks[i].CopyTo(span[offsets[i]..]);
        return profile;
    }

    private static (double X, double Y, double Z)? ReadXyz(ReadOnlySpan<byte> profile, string signature)
    {
        if (profile.Length < HeaderBytes + 4)
            return null;
        var count = BinaryPrimitives.ReadUInt32BigEndian(profile[HeaderBytes..]);
        if (count > 1024 || HeaderBytes + 4 + count * 12 > (uint)profile.Length)
            return null;

        var wanted = BinaryPrimitives.ReadUInt32BigEndian(Encoding.ASCII.GetBytes(signature));
        for (var i = 0; i < (int)count; i++)
        {
            var entry = profile.Slice(HeaderBytes + 4 + i * 12, 12);
            if (BinaryPrimitives.ReadUInt32BigEndian(entry) != wanted)
                continue;
            var offset = BinaryPrimitives.ReadUInt32BigEndian(entry[4..]);
            var length = BinaryPrimitives.ReadUInt32BigEndian(entry[8..]);
            if (length < 20 || offset > (uint)profile.Length - 20)
                return null;
            var data = profile.Slice((int)offset, 20);
            if (!data.StartsWith("XYZ "u8))
                return null;
            return (ReadFixed(data[8..]), ReadFixed(data[12..]), ReadFixed(data[16..]));
        }
        return null;
    }

    private static byte[] TextDescription(string text)
    {
        // ASCII text, then empty Unicode and ScriptCode descriptions, as ICC v2 lays them out.
        var ascii = Encoding.ASCII.GetBytes(text);
        var block = new byte[12 + ascii.Length + 1 + 4 + 4 + 2 + 1 + 67];
        Signature(block, "desc");
        BinaryPrimitives.WriteInt32BigEndian(block.AsSpan(8), ascii.Length + 1);
        ascii.CopyTo(block, 12);
        return block;
    }

    private static byte[] Text(string text)
    {
        var ascii = Encoding.ASCII.GetBytes(text);
        var block = new byte[8 + ascii.Length + 1];
        Signature(block, "text");
        ascii.CopyTo(block, 8);
        return block;
    }

    private static byte[] Xyz(double x, double y, double z)
    {
        var block = new byte[20];
        Signature(block, "XYZ ");
        Fixed(block.AsSpan(8), x);
        Fixed(block.AsSpan(12), y);
        Fixed(block.AsSpan(16), z);
        return block;
    }

    private static byte[] SrgbCurve()
    {
        var block = new byte[12 + CurvePoints * 2];
        Signature(block, "curv");
        BinaryPrimitives.WriteInt32BigEndian(block.AsSpan(8), CurvePoints);
        for (var i = 0; i < CurvePoints; i++)
        {
            var v = i / (double)(CurvePoints - 1);
            var linear = v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
            BinaryPrimitives.WriteUInt16BigEndian(block.AsSpan(12 + i * 2), (ushort)Math.Round(linear * 65535));
        }
        return block;
    }

    private static void Signature(Span<byte> destination, string signature)
        => Encoding.ASCII.GetBytes(signature, destination);

    private static void Fixed(Span<byte> destination, double value)
        => BinaryPrimitives.WriteInt32BigEndian(destination, (int)Math.Round(value * 65536));

    private static double ReadFixed(ReadOnlySpan<byte> bytes)
        => BinaryPrimitives.ReadInt32BigEndian(bytes) / 65536.0;
}
