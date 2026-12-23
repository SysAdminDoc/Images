using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using ImageMagick;

namespace Images.Tests;

/// <summary>
/// Photos the way cameras and Adobe programs write them: EXIF, XMP, IPTC, a color profile and a
/// comment, with small copies of the picture tucked away in every place programs put them.
/// </summary>
internal static class JpegMetadataSamples
{
    public const string ExtendedNote = "kept in the long packet";

    /// <summary>What an edit has to leave out: a preview of the picture as it was.</summary>
    public static readonly byte[] OldPicture = CreateOldPicture();

    /// <param name="hiddenLocation">Puts a location in the long XMP packet and in Photoshop's copy of the EXIF data.</param>
    public static string Write(string folder, string name, uint width, uint height, bool littleEndian = true, bool hiddenLocation = false)
    {
        using var image = new MagickImage(MagickColors.SteelBlue, width, height);
        using (var corner = new MagickImage(MagickColors.Orange, width / 4, height / 4))
            image.Composite(corner, 0, 0, CompositeOperator.Over);
        image.SetProfile(ColorProfiles.SRGB);
        image.Quality = 90;
        var jpeg = image.ToByteArray(MagickFormat.Jpeg);

        var photoshop = Photoshop();
        if (hiddenLocation)
            photoshop = [.. photoshop, .. Resource(1058, Exif(littleEndian, width, height)[6..])];
        var extended = Xmp(
            (hiddenLocation ? "xmlns:exif=\"http://ns.adobe.com/exif/1.0/\" exif:GPSLatitude=\"27,20.5N\" " : "") +
            "xmlns:GImage=\"http://ns.google.com/photos/1.0/image/\" GImage:Data=\"" + Convert.ToBase64String(OldPicture) + "\"",
            "<dc:source xmlns:dc=\"http://purl.org/dc/elements/1.1/\">" + ExtendedNote + "</dc:source>");
        var extendedName = Convert.ToHexString(MD5.HashData(extended));
        var pieces = extended.Chunk(extended.Length / 2 + 1).ToArray();

        byte[] segments =
        [
            .. Segment(0xE0, [.. "JFXX\0"u8, 0x10, .. OldPicture]),
            .. Segment(0xE1, Exif(littleEndian, width, height)),
            .. Segment(0xE1, [.. "http://ns.adobe.com/xap/1.0/\0"u8, .. MainXmp(width, height, extendedName)]),
            .. Segment(0xE1, ExtendedPiece(extendedName, extended.Length, 0, pieces[0])),
            .. Segment(0xE1, ExtendedPiece(extendedName, extended.Length, pieces[0].Length, pieces[1])),
            .. Segment(0xE2, [.. "MPF\0"u8, .. OldPicture]),
            .. Segment(0xE4, OldPicture),
            .. Segment(0xED, [.. "Photoshop 3.0\0"u8, .. photoshop[..100]]),
            .. Segment(0xED, [.. "Photoshop 3.0\0"u8, .. photoshop[100..]]),
            .. Segment(0xFE, "A comment"u8.ToArray())
        ];

        // Behind the JFIF segment, where cameras and editors put them.
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, [.. jpeg[..20], .. segments, .. jpeg[20..]]);
        return path;
    }

    public static byte[] Xmp(string attributes, string elements = "")
        => Encoding.UTF8.GetBytes(
            $"""
             <?xpacket begin="{'\uFEFF'}" id="W5M0MpCehiHzreSzNTczkc9d"?><x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#"><rdf:Description rdf:about="" {attributes}>{elements}</rdf:Description></rdf:RDF></x:xmpmeta><?xpacket end="w"?>
             """);

    /// <summary>EXIF data with a thumbnail, a maker-note preview and the picture size in all three places.</summary>
    public static byte[] Exif(bool littleEndian, uint width, uint height)
    {
        var exif = new ExifBuilder(littleEndian);
        var thumbnailAt = exif.Add(OldPicture);
        // Some makers alter the first byte of their preview.
        var makerNote = Encoding.ASCII.GetBytes("MAKER\0serial 123456").Concat(OldPicture.Skip(1).Prepend((byte)2)).ToArray();

        var interoperability = exif.AddDirectory(0,
            (0x0001, 2, "R98\0"u8.ToArray()),
            (0x1001, 4, exif.Long(width)),
            (0x1002, 4, exif.Long(height)));
        var details = exif.AddDirectory(0,
            (0x9003, 2, "2026:07:04 09:30:00\0"u8.ToArray()),
            (0x927C, 7, makerNote),
            (0xA002, 4, exif.Long(width)),
            (0xA003, 3, exif.Short(height)),
            (0xA005, 4, exif.Long(interoperability)));
        var location = exif.AddDirectory(0,
            (0x0001, 2, "N\0"u8.ToArray()),
            (0x0002, 5, [.. exif.Long(27), .. exif.Long(1), .. exif.Long(20), .. exif.Long(1), .. exif.Long(30), .. exif.Long(1)]));
        var thumbnails = exif.AddDirectory(0,
            (0x0103, 3, exif.Short(6)),
            (0x0201, 4, exif.Long(thumbnailAt)),
            (0x0202, 4, exif.Long((uint)OldPicture.Length)));
        return exif.Build(exif.AddDirectory(thumbnails,
            (0x0100, 3, exif.Short(width)),
            (0x0101, 3, exif.Short(height)),
            (0x010F, 2, "A camera maker\0"u8.ToArray()),
            (0x0112, 3, exif.Short(6)),
            (0x8769, 4, exif.Long(details)),
            (0x8825, 4, exif.Long(location))));
    }

    /// <summary>Photoshop resources: a caption (IPTC), the thumbnail in both its formats and a setting.</summary>
    public static byte[] Photoshop()
        =>
        [
            .. Resource(1028, [0x1C, 2, 120, 0, 9, .. "A caption"u8]),
            .. Resource(1033, OldPicture),
            .. Resource(1036, OldPicture),
            .. Resource(1037, [0, 0, 0, 120])
        ];

    /// <summary>True when any part of the old picture is still in the data, as bytes or as text.</summary>
    public static bool HoldsOldPicture(ReadOnlySpan<byte> data)
    {
        // Without the first byte, and long enough to be this picture and no other.
        var part = OldPicture.AsSpan(1, 60);
        var text = Encoding.ASCII.GetBytes(Convert.ToBase64String(OldPicture)[..60]);
        var pixels = OldPicture.AsSpan(OldPicture.Length - 40);
        return data.IndexOf(part) >= 0 || data.IndexOf(text) >= 0 || data.IndexOf(pixels) >= 0;
    }

    private static byte[] MainXmp(uint width, uint height, string extendedName)
        => Xmp(
            "xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmlns:exif=\"http://ns.adobe.com/exif/1.0/\" xmlns:tiff=\"http://ns.adobe.com/tiff/1.0/\" " +
            "xmlns:xmpNote=\"http://ns.adobe.com/xmp/note/\" xmlns:xmpGImg=\"http://ns.adobe.com/xap/1.0/g/img/\" " +
            $"xmp:Rating=\"4\" tiff:Orientation=\"6\" exif:PixelXDimension=\"{width}\" exif:PixelYDimension=\"{height}\" xmpNote:HasExtendedXMP=\"{extendedName}\"",
            $"<tiff:ImageWidth>{width}</tiff:ImageWidth><tiff:ImageLength>{height}</tiff:ImageLength>" +
            "<xmp:Thumbnails><rdf:Alt><rdf:li rdf:parseType=\"Resource\"><xmpGImg:width>32</xmpGImg:width><xmpGImg:image>" +
            Convert.ToBase64String(OldPicture) + "</xmpGImg:image></rdf:li></rdf:Alt></xmp:Thumbnails>");

    private static byte[] CreateOldPicture()
    {
        using var image = new MagickImage(MagickColors.Crimson, 32, 24);
        using (var detail = new MagickImage(MagickColors.Gold, 9, 7))
            image.Composite(detail, 5, 6, CompositeOperator.Over);
        image.Quality = 80;
        return image.ToByteArray(MagickFormat.Jpeg);
    }

    private static byte[] ExtendedPiece(string name, int length, int offset, byte[] piece)
    {
        var numbers = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(numbers, length);
        BinaryPrimitives.WriteInt32BigEndian(numbers.AsSpan(4), offset);
        return [.. "http://ns.adobe.com/xmp/extension/\0"u8, .. Encoding.ASCII.GetBytes(name), .. numbers, .. piece];
    }

    private static byte[] Segment(byte marker, byte[] payload)
        => [0xFF, marker, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2), .. payload];

    private static byte[] Resource(ushort id, byte[] data)
    {
        var numbers = new byte[8];
        BinaryPrimitives.WriteUInt16BigEndian(numbers, id);
        BinaryPrimitives.WriteInt32BigEndian(numbers.AsSpan(4), data.Length);
        return [.. "8BIM"u8, .. numbers, .. data, .. new byte[data.Length & 1]];
    }

    /// <summary>Puts a TIFF structure together by hand, so tests don't depend on the code they check.</summary>
    public sealed class ExifBuilder(bool littleEndian)
    {
        private readonly List<byte> _data = [.. new byte[8]];

        public uint Add(byte[] data)
        {
            if (_data.Count % 2 != 0)
                _data.Add(0);
            var at = (uint)_data.Count;
            _data.AddRange(data);
            return at;
        }

        public uint AddDirectory(uint next, params (ushort Tag, ushort Type, byte[] Value)[] entries)
        {
            var directory = new List<byte>(Short((uint)entries.Length));
            foreach (var (tag, type, value) in entries)
            {
                var size = type switch { 3 => 2, 4 => 4, 5 => 8, _ => 1 };
                directory.AddRange([.. Short(tag), .. Short(type), .. Long((uint)(value.Length / size))]);
                directory.AddRange(value.Length > 4 ? Long(Add(value)) : [.. value, .. new byte[4 - value.Length]]);
            }

            return Add([.. directory, .. Long(next)]);
        }

        public byte[] Build(uint main)
            => [.. "Exif\0\0"u8, .. littleEndian ? "II*\0"u8 : "MM\0*"u8, .. Long(main), .. _data.Skip(8)];

        public byte[] Short(uint value) => Order([(byte)value, (byte)(value >> 8)]);

        public byte[] Long(uint value) => Order([(byte)value, (byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24)]);

        private byte[] Order(byte[] value)
        {
            if (!littleEndian)
                Array.Reverse(value);
            return value;
        }
    }
}
