using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Xml.Linq;

namespace Images.Services;

public enum StackDescriptionKind
{
    OmeXml,
    ImageJ,
}

public sealed record StackChannel(string Name, Color Color);

/// <summary>
/// How a scientific TIFF's pages map to channels, Z slices and time points. <see cref="Order"/> is
/// the OME dimension order without the leading XY, fastest-changing first (ImageJ is always CZT).
/// </summary>
public sealed record StackDimensions(
    int Channels,
    int Slices,
    int Frames,
    string Order,
    StackDescriptionKind Kind,
    IReadOnlyList<StackChannel> ChannelInfo)
{
    public int PlaneCount => Channels * Slices * Frames;

    public int PageFor(int channel, int slice, int frame)
    {
        var page = 0;
        var stride = 1;
        foreach (var axis in Order)
        {
            var (index, size) = axis switch
            {
                'C' => (channel, Channels),
                'Z' => (slice, Slices),
                _ => (frame, Frames),
            };
            page += Math.Clamp(index, 0, size - 1) * stride;
            stride *= size;
        }

        return page;
    }

    public (int Channel, int Slice, int Frame) PositionOf(int page)
    {
        int channel = 0, slice = 0, frame = 0;
        var rest = Math.Clamp(page, 0, PlaneCount - 1);
        foreach (var axis in Order)
        {
            var size = axis switch { 'C' => Channels, 'Z' => Slices, _ => Frames };
            var index = rest % size;
            rest /= size;
            switch (axis)
            {
                case 'C': channel = index; break;
                case 'Z': slice = index; break;
                default: frame = index; break;
            }
        }

        return (channel, slice, frame);
    }
}

/// <summary>
/// Reads channel, Z and time sizes from page 0's ImageDescription: OME-XML (Bio-Formats, OME-TIFF
/// writers) or ImageJ's hyperstack text. Only the TIFF header and first directory are read, never
/// the pixels. A TIFF without either description is a plain page list and returns null.
/// </summary>
public static class StackDimensionReader
{
    private const ushort ImageDescriptionTag = 270;
    private const int MaxDescriptionBytes = (int)BoundedXmlReader.MaxDocumentBytes;
    private const int MaxDirectoryEntries = 4096;

    // ImageJ's own composite colours, in its order; two channels read best as green and magenta.
    private static readonly Color[] DefaultColors =
    [
        Colors.Red, Color.FromRgb(0, 255, 0), Colors.Blue, Colors.White, Colors.Cyan, Colors.Magenta, Colors.Yellow,
    ];

    public static StackDimensions? TryRead(string tiffPath, int pageCount)
    {
        string? description;
        try
        {
            description = ReadFirstImageDescription(tiffPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }

        var dimensions = Parse(description);
        return dimensions is not null && dimensions.PlaneCount >= 2 && dimensions.PlaneCount <= pageCount
            ? dimensions
            : null;
    }

    internal static StackDimensions? Parse(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
            return null;

        var text = description.TrimStart();
        if (text.StartsWith("ImageJ=", StringComparison.Ordinal))
            return ParseImageJ(text);
        return text.StartsWith('<') && text.Contains("OME", StringComparison.Ordinal) ? ParseOme(text) : null;
    }

    internal static StackDimensions? ParseImageJ(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            var equals = line.IndexOf('=');
            if (equals > 0)
                values[line[..equals].Trim()] = line[(equals + 1)..].Trim();
        }

        int Size(string key) => values.TryGetValue(key, out var raw) &&
            int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) && size > 0 ? size : 1;

        var channels = Size("channels");
        var slices = Size("slices");
        var frames = Size("frames");
        if (channels * slices * frames < 2)
            return null;

        return new StackDimensions(channels, slices, frames, "CZT", StackDescriptionKind.ImageJ, DefaultChannels(channels));
    }

    internal static StackDimensions? ParseOme(string xml)
    {
        XDocument document;
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
            document = BoundedXmlReader.Load(stream);
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or InvalidDataException)
        {
            return null;
        }

        var pixels = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "Pixels");
        if (pixels is null)
            return null;

        var order = ((string?)pixels.Attribute("DimensionOrder") ?? "XYCZT").ToUpperInvariant();
        if (order.Length != 5 || !order.StartsWith("XY", StringComparison.Ordinal) ||
            !order[2..].OrderBy(axis => axis).SequenceEqual("CTZ"))
            return null;

        int Size(string name) => int.TryParse((string?)pixels.Attribute(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) && size > 0 ? size : 1;

        var sizeC = Size("SizeC");
        var slices = Size("SizeZ");
        var frames = Size("SizeT");
        var channelElements = pixels.Elements().Where(element => element.Name.LocalName == "Channel").ToList();
        // An RGB channel holds its samples inside one plane, so the planes per position follow
        // the Channel elements rather than SizeC.
        var channels = channelElements.Count > 0 && sizeC % channelElements.Count == 0 ? channelElements.Count : sizeC;
        if (channels * slices * frames < 2)
            return null;

        var defaults = DefaultChannels(channels);
        var info = new List<StackChannel>(channels);
        for (var i = 0; i < channels; i++)
        {
            var element = i < channelElements.Count ? channelElements[i] : null;
            var name = (string?)element?.Attribute("Name");
            var color = int.TryParse((string?)element?.Attribute("Color"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rgba)
                ? Color.FromRgb((byte)(rgba >> 24), (byte)(rgba >> 16), (byte)(rgba >> 8))
                : defaults[i].Color;
            // OME's default Color is opaque white (-1); keep the palette so channels stay apart.
            if (rgba == -1 && channels > 1)
                color = defaults[i].Color;
            info.Add(new StackChannel(string.IsNullOrWhiteSpace(name) ? defaults[i].Name : name.Trim(), color));
        }

        return new StackDimensions(channels, slices, frames, order[2..], StackDescriptionKind.OmeXml, info);
    }

    private static List<StackChannel> DefaultChannels(int count)
    {
        var list = new List<StackChannel>(count);
        for (var i = 0; i < count; i++)
        {
            var color = count switch
            {
                1 => Colors.White,
                2 => i == 0 ? Color.FromRgb(0, 255, 0) : Colors.Magenta,
                _ => DefaultColors[i % DefaultColors.Length],
            };
            list.Add(new StackChannel(Localization.Strings.Format(nameof(Localization.Strings.MainStackChannelFormat), i + 1), color));
        }

        return list;
    }

    /// <summary>Tag 270 of the first directory, from a classic or BigTIFF header.</summary>
    internal static string? ReadFirstImageDescription(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> header = stackalloc byte[16];
        if (stream.Read(header) < 8)
            return null;

        var little = header[0] == (byte)'I' && header[1] == (byte)'I';
        if (!little && !(header[0] == (byte)'M' && header[1] == (byte)'M'))
            return null;

        ushort U16(ReadOnlySpan<byte> b) => little ? BinaryPrimitives.ReadUInt16LittleEndian(b) : BinaryPrimitives.ReadUInt16BigEndian(b);
        uint U32(ReadOnlySpan<byte> b) => little ? BinaryPrimitives.ReadUInt32LittleEndian(b) : BinaryPrimitives.ReadUInt32BigEndian(b);
        ulong U64(ReadOnlySpan<byte> b) => little ? BinaryPrimitives.ReadUInt64LittleEndian(b) : BinaryPrimitives.ReadUInt64BigEndian(b);

        var magic = U16(header[2..]);
        var big = magic == 43;
        if (magic != 42 && !big)
            return null;

        var directory = big ? U64(header[8..]) : U32(header[4..]);
        if (directory == 0 || directory >= (ulong)stream.Length)
            return null;

        stream.Position = (long)directory;
        var countBytes = new byte[big ? 8 : 2];
        stream.ReadExactly(countBytes);
        var count = big ? U64(countBytes) : U16(countBytes);
        if (count > MaxDirectoryEntries)
            return null;

        var entrySize = big ? 20 : 12;
        var entries = new byte[(int)count * entrySize];
        stream.ReadExactly(entries);
        for (var i = 0; i < (int)count; i++)
        {
            var entry = entries.AsSpan(i * entrySize, entrySize);
            if (U16(entry) != ImageDescriptionTag)
                continue;

            var length = big ? U64(entry[4..]) : U32(entry[4..]);
            if (length == 0 || length > MaxDescriptionBytes)
                return null;

            byte[] value;
            if (length <= (ulong)(big ? 8 : 4))
            {
                value = entry.Slice(big ? 12 : 8, (int)length).ToArray();
            }
            else
            {
                var offset = big ? U64(entry[12..]) : U32(entry[8..]);
                if (offset + length > (ulong)stream.Length)
                    return null;
                stream.Position = (long)offset;
                value = new byte[(int)length];
                stream.ReadExactly(value);
            }

            return Encoding.UTF8.GetString(value).TrimEnd('\0');
        }

        return null;
    }
}
