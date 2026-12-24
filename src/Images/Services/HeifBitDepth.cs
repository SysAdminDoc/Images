using System.Buffers.Binary;

namespace Images.Services;

/// <summary>
/// Reads the bit depth an HEIF or AVIF file declares, without decoding it: the 'pixi' property,
/// or the codec configuration in 'hvcC' (HEVC) or 'av1C' (AV1). The highest depth found wins, so a
/// 10-bit picture with an 8-bit thumbnail counts as 10-bit.
/// </summary>
internal static class HeifBitDepth
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".avif", ".heic", ".heif", ".hif"
    };

    public static bool IsHeifExtension(string extension) => Extensions.Contains(extension);

    /// <summary>Returns the highest declared bit depth, or null when none can be read.</summary>
    public static int? Read(ReadOnlySpan<byte> data)
    {
        int? depth = null;
        foreach (var at in Find(data, "pixi"u8, minimumSize: 13))
        {
            // version and flags (4), channel count (1), then one depth byte per channel
            var channels = data[at + 8];
            if (data[at + 4] != 0 || channels is 0 or > 4 || BoxSize(data, at) != 13 + channels)
                continue;
            for (var i = 0; i < channels; i++)
                depth = Max(depth, data[at + 9 + i]);
        }

        foreach (var at in Find(data, "hvcC"u8, minimumSize: 8 + 23))
        {
            if (data[at + 4] != 1)
                continue; // configurationVersion
            depth = Max(depth, (data[at + 4 + 17] & 0x07) + 8);
            depth = Max(depth, (data[at + 4 + 18] & 0x07) + 8);
        }

        foreach (var at in Find(data, "av1C"u8, minimumSize: 8 + 4))
        {
            if (data[at + 4] != 0x81)
                continue; // marker and version
            var flags = data[at + 6];
            var highBitDepth = (flags & 0x40) != 0;
            var twelveBit = (flags & 0x20) != 0;
            depth = Max(depth, highBitDepth ? (twelveBit ? 12 : 10) : 8);
        }

        return depth;
    }

    private static int? Max(int? current, int candidate)
        => current is { } value && value >= candidate ? value : candidate;

    private static uint BoxSize(ReadOnlySpan<byte> data, int typeIndex)
        => BinaryPrimitives.ReadUInt32BigEndian(data.Slice(typeIndex - 4, 4));

    // Indexes of the box type, for boxes whose size field is plausible and that fit in the data.
    private static List<int> Find(ReadOnlySpan<byte> data, ReadOnlySpan<byte> type, int minimumSize)
    {
        var found = new List<int>();
        var offset = 0;
        while (offset < data.Length)
        {
            var index = data[offset..].IndexOf(type);
            if (index < 0)
                break;
            var at = offset + index;
            offset = at + type.Length;
            if (at < 4)
                continue;
            var size = BoxSize(data, at);
            if (size >= minimumSize && size <= 4096 && at - 4 + size <= data.Length)
                found.Add(at);
        }

        return found;
    }
}
