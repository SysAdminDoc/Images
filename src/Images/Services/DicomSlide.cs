using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Images.Services;

/// <summary>
/// Tells a DICOM whole-slide image from other DICOM by its header, without decoding anything.
/// A slide is stored as a series: one file per zoom level plus label and overview pictures.
/// OpenSlide opens the whole series from any one of those files.
/// </summary>
internal static class DicomSlide
{
    /// <summary>VL Whole Slide Microscopy Image Storage.</summary>
    internal const string WholeSlideClass = "1.2.840.10008.5.1.4.1.1.77.1.6";

    private const string ExplicitLittleEndian = "1.2.840.10008.1.2.1";
    private const int PreambleLength = 132;
    private const int MetaReadBytes = 2048;
    // The series number sits in group 0020, ahead of the pixels and the colour profile.
    private const int SeriesReadBytes = 64 * 1024;
    private const int MaxDepth = 8;

    private static readonly HashSet<string> Extensions = new([".dcm", ".dicom"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> LongLengthTypes = new(StringComparer.Ordinal)
    {
        "OB", "OD", "OF", "OL", "OV", "OW", "SQ", "SV", "UC", "UN", "UR", "UT", "UV",
    };

    internal static bool HasDicomExtension(string path) => Extensions.Contains(Path.GetExtension(path));

    /// <summary>True when the file's header names the whole-slide storage class.</summary>
    internal static bool IsWholeSlide(string path)
        => HasDicomExtension(path) && ReadStart(path, MetaReadBytes) is { } start && IsWholeSlide(start);

    /// <summary>
    /// The series a whole-slide file belongs to, or null when the file isn't a whole-slide image or
    /// its header can't be followed that far. Only explicit little-endian files are read, which is
    /// what every compressed slide uses.
    /// </summary>
    internal static string? SeriesOf(string path)
    {
        if (!IsWholeSlide(path) || ReadStart(path, SeriesReadBytes) is not { } start)
            return null;
        if (MetaValue(start, 0x0010, out var dataStart) != ExplicitLittleEndian)
            return null;

        var position = dataStart;
        return FindSeries(start, ref position, depth: 0);
    }

    /// <summary>
    /// Leaves one file of each whole-slide series in <paramref name="files"/>, the first in the
    /// list's order, and returns every file taken out with the one that stands for it.
    /// </summary>
    internal static Dictionary<string, string> CollapseSeries(List<string> files)
    {
        var hidden = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? shownBySeries = null;
        foreach (var file in files)
        {
            if (SeriesOf(file) is not { Length: > 0 } series)
                continue;

            // Two folders never share a series in one list, but an explicit list can span folders.
            var key = Path.GetDirectoryName(file) + "|" + series;
            shownBySeries ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (shownBySeries.TryGetValue(key, out var shown))
                hidden[file] = shown;
            else
                shownBySeries[key] = file;
        }

        if (hidden.Count > 0)
            files.RemoveAll(hidden.ContainsKey);
        return hidden;
    }

    private static bool IsWholeSlide(ReadOnlySpan<byte> start)
        => MetaValue(start, 0x0002, out _) == WholeSlideClass;

    /// <summary>
    /// One text value from the file meta group (0002), which is always explicit little-endian, and
    /// where the group ends. Null when the file isn't DICOM or has no such value.
    /// </summary>
    private static string? MetaValue(ReadOnlySpan<byte> start, ushort element, out int groupEnd)
    {
        groupEnd = 0;
        if (start.Length < PreambleLength || !start.Slice(PreambleLength - 4, 4).SequenceEqual("DICM"u8))
            return null;

        string? value = null;
        var position = PreambleLength;
        while (TryReadHeader(start, position, out var group, out var tag, out var valueStart, out var length) && group == 0x0002)
        {
            if (length == uint.MaxValue || valueStart + (long)length > start.Length)
                return null;
            if (tag == element)
                value = Text(start.Slice(valueStart, (int)length));
            position = valueStart + (int)length;
        }

        groupEnd = position;
        return value;
    }

    // Walks the elements in tag order up to the series number (0020,000E), stepping over nested sequences.
    private static string? FindSeries(ReadOnlySpan<byte> data, ref int position, int depth)
    {
        while (TryReadHeader(data, position, out var group, out var element, out var valueStart, out var length))
        {
            if (group == 0x0020 && element == 0x000E)
                return length != uint.MaxValue && valueStart + (long)length <= data.Length ? Text(data.Slice(valueStart, (int)length)) : null;
            if (group > 0x0020 || (group == 0x0020 && element > 0x000E))
                return null;

            position = valueStart;
            if (length != uint.MaxValue)
            {
                if (position + (long)length > data.Length)
                    return null;
                position += (int)length;
            }
            else if (!SkipItems(data, ref position, depth + 1))
            {
                return null;
            }
        }

        return null;
    }

    // Steps over the items of a sequence of unknown length, up to its end marker (FFFE,E0DD).
    private static bool SkipItems(ReadOnlySpan<byte> data, ref int position, int depth)
    {
        if (depth > MaxDepth)
            return false;

        while (position + 8 <= data.Length)
        {
            var group = BinaryPrimitives.ReadUInt16LittleEndian(data[position..]);
            var element = BinaryPrimitives.ReadUInt16LittleEndian(data[(position + 2)..]);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(data[(position + 4)..]);
            position += 8;
            if (group != 0xFFFE)
                return false;
            if (element == 0xE0DD)
                return true;
            if (element != 0xE000)
                return false;

            if (length != uint.MaxValue)
            {
                if (position + (long)length > data.Length)
                    return false;
                position += (int)length;
                continue;
            }

            if (!SkipItemOfUnknownLength(data, ref position, depth))
                return false;
        }

        return false;
    }

    // Steps over the elements of one item, up to its end marker (FFFE,E00D).
    private static bool SkipItemOfUnknownLength(ReadOnlySpan<byte> data, ref int position, int depth)
    {
        while (position + 8 <= data.Length)
        {
            if (BinaryPrimitives.ReadUInt16LittleEndian(data[position..]) == 0xFFFE
                && BinaryPrimitives.ReadUInt16LittleEndian(data[(position + 2)..]) == 0xE00D)
            {
                position += 8;
                return true;
            }

            if (!TryReadHeader(data, position, out _, out _, out var valueStart, out var length))
                return false;

            position = valueStart;
            if (length != uint.MaxValue)
            {
                if (position + (long)length > data.Length)
                    return false;
                position += (int)length;
            }
            else if (!SkipItems(data, ref position, depth + 1))
            {
                return false;
            }
        }

        return false;
    }

    // One explicit little-endian element header: tag, two-letter type, then a 2-byte or 4-byte length.
    private static bool TryReadHeader(ReadOnlySpan<byte> data, int position, out ushort group, out ushort element, out int valueStart, out uint length)
    {
        group = element = 0;
        valueStart = 0;
        length = 0;
        if (position < 0 || position + 8 > data.Length)
            return false;

        group = BinaryPrimitives.ReadUInt16LittleEndian(data[position..]);
        element = BinaryPrimitives.ReadUInt16LittleEndian(data[(position + 2)..]);
        var type = data.Slice(position + 4, 2);
        if (type[0] is < (byte)'A' or > (byte)'Z' || type[1] is < (byte)'A' or > (byte)'Z')
            return false;

        if (LongLengthTypes.Contains(Encoding.ASCII.GetString(type)))
        {
            if (position + 12 > data.Length)
                return false;
            length = BinaryPrimitives.ReadUInt32LittleEndian(data[(position + 8)..]);
            valueStart = position + 12;
        }
        else
        {
            length = BinaryPrimitives.ReadUInt16LittleEndian(data[(position + 6)..]);
            valueStart = position + 8;
        }

        return true;
    }

    private static string Text(ReadOnlySpan<byte> value) => Encoding.ASCII.GetString(value).TrimEnd('\0', ' ');

    private static byte[]? ReadStart(string path, int count)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            var buffer = new byte[(int)Math.Min(count, stream.Length)];
            stream.ReadExactly(buffer);
            return buffer;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
        {
            return null;
        }
    }
}
