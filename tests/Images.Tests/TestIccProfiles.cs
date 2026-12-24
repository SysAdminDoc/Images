using System.Buffers.Binary;
using System.Text;

namespace Images.Tests;

/// <summary>
/// Small ICC v2 display profiles built in code, so tests need no third-party .icc file. Display P3
/// here uses its D50-adapted primaries with a 2.2 gamma curve, close enough to tell it from sRGB.
/// </summary>
internal static class TestIccProfiles
{
    public static byte[] DisplayP3()
        => MatrixProfile(
            "Display P3",
            red: (0.5151, 0.2412, -0.0011),
            green: (0.2920, 0.6922, 0.0419),
            blue: (0.1571, 0.0666, 0.7841));

    private static byte[] MatrixProfile(
        string description,
        (double X, double Y, double Z) red,
        (double X, double Y, double Z) green,
        (double X, double Y, double Z) blue)
    {
        var d50 = (0.9642, 1.0, 0.8249);
        var tags = new List<(string Signature, byte[] Data)>
        {
            ("desc", TextDescription(description)),
            ("cprt", Text("No copyright, test data.")),
            ("wtpt", Xyz(d50)),
            ("rXYZ", Xyz(red)),
            ("gXYZ", Xyz(green)),
            ("bXYZ", Xyz(blue)),
            ("rTRC", Gamma(2.2)),
        };

        // gTRC and bTRC point at the rTRC data.
        var tableSize = 4 + (tags.Count + 2) * 12;
        var offsets = new List<int>();
        var offset = 128 + tableSize;
        foreach (var (_, data) in tags)
        {
            offsets.Add(offset);
            offset += Align(data.Length);
        }

        var profile = new byte[offset];
        var span = profile.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(span[0..], (uint)profile.Length);
        BinaryPrimitives.WriteUInt32BigEndian(span[8..], 0x02100000);
        Ascii("mntr").CopyTo(span[12..]);
        Ascii("RGB ").CopyTo(span[16..]);
        Ascii("XYZ ").CopyTo(span[20..]);
        BinaryPrimitives.WriteUInt16BigEndian(span[24..], 2026);
        BinaryPrimitives.WriteUInt16BigEndian(span[26..], 1);
        BinaryPrimitives.WriteUInt16BigEndian(span[28..], 1);
        Ascii("acsp").CopyTo(span[36..]);
        WriteXyz(span[68..], d50);

        BinaryPrimitives.WriteUInt32BigEndian(span[128..], (uint)(tags.Count + 2));
        var entry = 132;
        void WriteEntry(string signature, int at, int length)
        {
            Ascii(signature).CopyTo(profile, entry);
            BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(entry + 4), (uint)at);
            BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(entry + 8), (uint)length);
            entry += 12;
        }

        for (var i = 0; i < tags.Count; i++)
        {
            WriteEntry(tags[i].Signature, offsets[i], tags[i].Data.Length);
            tags[i].Data.CopyTo(span[offsets[i]..]);
        }

        var trc = tags.Count - 1;
        WriteEntry("gTRC", offsets[trc], tags[trc].Data.Length);
        WriteEntry("bTRC", offsets[trc], tags[trc].Data.Length);
        return profile;
    }

    private static byte[] TextDescription(string text)
    {
        var ascii = Ascii(text);
        var data = new byte[12 + ascii.Length + 1 + 4 + 4 + 2 + 1 + 67];
        Ascii("desc").CopyTo(data, 0);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), (uint)(ascii.Length + 1));
        ascii.CopyTo(data, 12);
        return data;
    }

    private static byte[] Text(string text)
    {
        var ascii = Ascii(text);
        var data = new byte[8 + ascii.Length + 1];
        Ascii("text").CopyTo(data, 0);
        ascii.CopyTo(data, 8);
        return data;
    }

    private static byte[] Xyz((double X, double Y, double Z) value)
    {
        var data = new byte[20];
        Ascii("XYZ ").CopyTo(data, 0);
        WriteXyz(data.AsSpan(8), value);
        return data;
    }

    private static byte[] Gamma(double gamma)
    {
        var data = new byte[14];
        Ascii("curv").CopyTo(data, 0);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(12), (ushort)Math.Round(gamma * 256));
        return data;
    }

    private static void WriteXyz(Span<byte> target, (double X, double Y, double Z) value)
    {
        BinaryPrimitives.WriteInt32BigEndian(target, S15Fixed16(value.X));
        BinaryPrimitives.WriteInt32BigEndian(target[4..], S15Fixed16(value.Y));
        BinaryPrimitives.WriteInt32BigEndian(target[8..], S15Fixed16(value.Z));
    }

    private static int S15Fixed16(double value) => (int)Math.Round(value * 65536);

    private static int Align(int length) => (length + 3) & ~3;

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);
}
