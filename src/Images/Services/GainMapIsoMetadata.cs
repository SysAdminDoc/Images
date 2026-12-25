using System.Buffers.Binary;
using System.Text;

namespace Images.Services;

/// <summary>The boost range an ISO 21496-1 gain map declares, in stops (log2).</summary>
public sealed record IsoGainMapRange(
    double MinBoostStops,
    double MaxBoostStops,
    double HdrCapacityMinStops,
    double HdrCapacityMaxStops);

/// <summary>
/// V140-224: finds ISO 21496-1 gain maps outside JPEG. AVIF and HEIF carry one as a <c>tmap</c>
/// item, JPEG XL as a <c>jhgm</c> box, and a JPEG as an APP2 segment named
/// <c>urn:iso:std:iso:ts:21496:-1</c>. The metadata layout follows libultrahdr's
/// <c>decodeGainmapMetadata</c>, libavif's <c>tmap</c> reader and libjxl's gain map bundle.
/// </summary>
internal static class GainMapIsoMetadata
{
    private static readonly byte[] JxlSignature = [0, 0, 0, 0x0C, (byte)'J', (byte)'X', (byte)'L', (byte)' ', 0x0D, 0x0A, 0x87, 0x0A];
    private static readonly byte[] JpegUrn = Encoding.ASCII.GetBytes("urn:iso:std:iso:ts:21496:-1\0");

    /// <summary>
    /// Whether the file's container holds a gain map (a <c>tmap</c> item or a <c>jhgm</c> box), and
    /// its range when the metadata could be read.
    /// </summary>
    public static (bool Found, IsoGainMapRange? Range) FindInContainer(ReadOnlySpan<byte> file)
    {
        if (file.StartsWith(JxlSignature))
        {
            foreach (var (type, payload) in Boxes(file, 0, file.Length))
            {
                if (type != "jhgm")
                    continue;

                // jhgm_version, then a 16-bit big-endian metadata size and the ISO 21496-1 metadata.
                if (payload.Start + 3 > payload.End)
                    return (true, null);
                var size = BinaryPrimitives.ReadUInt16BigEndian(file.Slice(payload.Start + 1, 2));
                var start = payload.Start + 3;
                return (true, start + size <= payload.End ? Parse(file.Slice(start, size)) : null);
            }

            return (false, null);
        }

        if (file.Length < 12 || !file.Slice(4, 4).SequenceEqual("ftyp"u8))
            return (false, null);

        foreach (var (type, meta) in Boxes(file, 0, file.Length))
        {
            if (type == "meta")
                return FindToneMapItem(file, meta.Start + 4, meta.End);
        }

        return (false, null);
    }

    /// <summary>The range in a JPEG's ISO 21496-1 APP2 segment, or null when only the version is there.</summary>
    public static IsoGainMapRange? FindInJpeg(ReadOnlySpan<byte> file)
    {
        var position = 0;
        while (position < file.Length)
        {
            var found = file[position..].IndexOf(JpegUrn);
            if (found < 0)
                return null;

            var start = position + found + JpegUrn.Length;
            // The segment length sits in the two bytes before the name and counts itself.
            var segmentStart = position + found - 2;
            if (segmentStart >= 0)
            {
                var segmentEnd = segmentStart + BinaryPrimitives.ReadUInt16BigEndian(file.Slice(segmentStart, 2));
                if (segmentEnd > start && segmentEnd <= file.Length && Parse(file[start..segmentEnd]) is { } range)
                    return range;
            }

            position = start;
        }

        return null;
    }

    /// <summary>Reads ISO 21496-1 gain map metadata, starting with its minimum and writer versions.</summary>
    internal static IsoGainMapRange? Parse(ReadOnlySpan<byte> data)
    {
        var reader = new Reader(data);
        if (!reader.U16(out var minimumVersion) || minimumVersion != 0 || !reader.U16(out _) || !reader.U8(out var flags))
            return null;

        var channels = (flags & 0x80) != 0 ? 3 : 1;
        double baseHeadroom, alternateHeadroom;
        var minimum = double.MaxValue;
        var maximum = double.MinValue;
        if ((flags & 0x08) != 0)
        {
            if (!reader.U32(out var denominator) || denominator == 0 || !reader.U32(out var baseN) || !reader.U32(out var alternateN))
                return null;
            (baseHeadroom, alternateHeadroom) = ((double)baseN / denominator, (double)alternateN / denominator);
            for (var c = 0; c < channels; c++)
            {
                if (!reader.S32(out var minN) || !reader.S32(out var maxN) || !reader.Skip(12))
                    return null;
                minimum = Math.Min(minimum, (double)minN / denominator);
                maximum = Math.Max(maximum, (double)maxN / denominator);
            }
        }
        else
        {
            if (!reader.Fraction(signed: false, out baseHeadroom) || !reader.Fraction(signed: false, out alternateHeadroom))
                return null;
            for (var c = 0; c < channels; c++)
            {
                if (!reader.Fraction(signed: true, out var min) || !reader.Fraction(signed: true, out var max) || !reader.Skip(24))
                    return null;
                minimum = Math.Min(minimum, min);
                maximum = Math.Max(maximum, max);
            }
        }

        return new IsoGainMapRange(
            minimum,
            maximum,
            Math.Min(baseHeadroom, alternateHeadroom),
            Math.Max(baseHeadroom, alternateHeadroom));
    }

    private static (bool Found, IsoGainMapRange? Range) FindToneMapItem(ReadOnlySpan<byte> file, int start, int end)
    {
        uint? toneMapItem = null;
        (int Start, int End)? itemData = null;
        (int Start, int End)? locations = null;
        foreach (var (type, box) in Boxes(file, start, end))
        {
            switch (type)
            {
                case "iinf":
                    toneMapItem = FindItemOfType(file, box.Start, box.End, "tmap");
                    break;
                case "iloc":
                    locations = box;
                    break;
                case "idat":
                    itemData = box;
                    break;
            }
        }

        if (toneMapItem is not { } item)
            return (false, null);
        if (locations is not { } iloc || ItemExtent(file, iloc.Start, iloc.End, item) is not { } extent)
            return (true, null);

        var (method, offset, length) = extent;
        var dataStart = method switch
        {
            0 => offset,
            1 when itemData is { } idat => idat.Start + offset,
            _ => -1L,
        };
        var dataEnd = dataStart + length;
        if (dataStart < 0 || dataEnd > (method == 1 ? itemData!.Value.End : file.Length) || length < 1)
            return (true, null);

        // The tmap item starts with its own version byte (0) before the ISO 21496-1 metadata.
        var payload = file.Slice((int)dataStart, (int)length);
        return (true, payload[0] == 0 ? Parse(payload[1..]) : null);
    }

    private static uint? FindItemOfType(ReadOnlySpan<byte> file, int start, int end, string itemType)
    {
        var reader = new Reader(file[start..end]);
        if (!reader.U8(out var version) || !reader.Skip(3))
            return null;
        var entriesStart = start + (version == 0 ? 6 : 8);
        foreach (var (type, infe) in Boxes(file, entriesStart, end))
        {
            if (type != "infe")
                continue;

            var entry = new Reader(file[infe.Start..infe.End]);
            if (!entry.U8(out var entryVersion) || entryVersion < 2 || !entry.Skip(3))
                continue;
            uint id;
            if (entryVersion == 2)
            {
                if (!entry.U16(out var shortId))
                    continue;
                id = shortId;
            }
            else if (!entry.U32(out id))
            {
                continue;
            }

            if (entry.Skip(2) && entry.FourCc(out var found) && found == itemType)
                return id;
        }

        return null;
    }

    private static (int Method, long Offset, long Length)? ItemExtent(ReadOnlySpan<byte> file, int start, int end, uint item)
    {
        var reader = new Reader(file[start..end]);
        if (!reader.U8(out var version) || version > 2 || !reader.Skip(3) || !reader.U8(out var sizes) || !reader.U8(out var moreSizes))
            return null;
        var (offsetSize, lengthSize) = (sizes >> 4, sizes & 0x0F);
        var (baseOffsetSize, indexSize) = (moreSizes >> 4, version is 1 or 2 ? moreSizes & 0x0F : 0);
        uint count;
        if (version < 2)
        {
            if (!reader.U16(out var shortCount))
                return null;
            count = shortCount;
        }
        else if (!reader.U32(out count))
        {
            return null;
        }

        for (var i = 0u; i < count; i++)
        {
            uint id;
            if (version < 2)
            {
                if (!reader.U16(out var shortId))
                    return null;
                id = shortId;
            }
            else if (!reader.U32(out id))
            {
                return null;
            }

            var method = 0;
            if (version is 1 or 2)
            {
                if (!reader.U16(out var methodField))
                    return null;
                method = methodField & 0x0F;
            }

            if (!reader.Skip(2) || !reader.Sized(baseOffsetSize, out var baseOffset) || !reader.U16(out var extents))
                return null;
            long firstOffset = 0, firstLength = 0;
            for (var e = 0; e < extents; e++)
            {
                if (!reader.Sized(indexSize, out _) || !reader.Sized(offsetSize, out var offset) || !reader.Sized(lengthSize, out var length))
                    return null;
                if (e == 0)
                    (firstOffset, firstLength) = (offset, length);
            }

            if (id == item)
                return extents == 0 ? null : (method, baseOffset + firstOffset, firstLength);
        }

        return null;
    }

    /// <summary>The boxes between two offsets, as their type and the bounds of their payload.</summary>
    private static List<(string Type, (int Start, int End) Payload)> Boxes(ReadOnlySpan<byte> file, int start, int end)
    {
        var boxes = new List<(string, (int, int))>();
        var position = start;
        while (position + 8 <= end)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(file.Slice(position, 4));
            var type = Encoding.Latin1.GetString(file.Slice(position + 4, 4));
            var header = 8;
            if (size == 1)
            {
                if (position + 16 > end)
                    break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(file.Slice(position + 8, 8));
                header = 16;
            }
            else if (size == 0)
            {
                size = end - position;
            }

            if (size < header || position + size > end)
            {
                // A box cut off by the scan window still counts, so its type is seen.
                boxes.Add((type, (position + header, end)));
                break;
            }

            boxes.Add((type, (position + header, (int)(position + size))));
            position += (int)size;
        }

        return boxes;
    }

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _position;

        public bool Skip(int count)
        {
            if (count < 0 || _position + count > _data.Length)
                return false;
            _position += count;
            return true;
        }

        public bool U8(out byte value)
        {
            value = 0;
            if (_position + 1 > _data.Length)
                return false;
            value = _data[_position++];
            return true;
        }

        public bool U16(out ushort value)
        {
            value = 0;
            if (_position + 2 > _data.Length)
                return false;
            value = BinaryPrimitives.ReadUInt16BigEndian(_data.Slice(_position, 2));
            _position += 2;
            return true;
        }

        public bool U32(out uint value)
        {
            value = 0;
            if (_position + 4 > _data.Length)
                return false;
            value = BinaryPrimitives.ReadUInt32BigEndian(_data.Slice(_position, 4));
            _position += 4;
            return true;
        }

        public bool S32(out int value)
        {
            var ok = U32(out var raw);
            value = unchecked((int)raw);
            return ok;
        }

        public bool Fraction(bool signed, out double value)
        {
            value = 0;
            if (!U32(out var numerator) || !U32(out var denominator) || denominator == 0)
                return false;
            value = (signed ? unchecked((int)numerator) : (double)numerator) / denominator;
            return true;
        }

        public bool Sized(int bytes, out long value)
        {
            value = 0;
            switch (bytes)
            {
                case 0:
                    return true;
                case 4:
                    var ok = U32(out var small);
                    value = small;
                    return ok;
                case 8:
                    if (!U32(out var high) || !U32(out var low))
                        return false;
                    value = (long)(((ulong)high << 32) | low);
                    return value >= 0;
                default:
                    return false;
            }
        }

        public bool FourCc(out string value)
        {
            value = "";
            if (_position + 4 > _data.Length)
                return false;
            value = Encoding.Latin1.GetString(_data.Slice(_position, 4));
            _position += 4;
            return true;
        }
    }
}
