using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using ImageMagick;

namespace Images.Services;

/// <summary>
/// Brings embedded metadata in line with a picture that was just cropped, turned or resized. The
/// recorded pixel size is updated, the orientation becomes "upright" (pictures are turned when they
/// are read), and every small copy of the old picture is removed, because a thumbnail left in place
/// still shows what was cropped away. All other tags stay as they were.
/// Damaged metadata is left alone rather than failing the edit.
/// </summary>
internal static class EditedMetadata
{
    private const ushort ShortType = 3;
    private const ushort LongType = 4;
    private const int MaxThumbnailStrips = 256;

    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace XmpBasic = "http://ns.adobe.com/xap/1.0/";
    private static readonly XNamespace XmpExif = "http://ns.adobe.com/exif/1.0/";
    private static readonly XNamespace XmpTiff = "http://ns.adobe.com/tiff/1.0/";

    /// <summary>Call with the finished picture, right before it is written.</summary>
    /// <param name="regions">How the edit moved the picture, so saved face and object regions follow.</param>
    internal static void Refresh(IMagickImage<float> image, RegionMap? regions = null)
    {
        regions ??= RegionMap.Start((int)image.Width, (int)image.Height);
        var orientation = image.GetProfile("exif")?.ToByteArray() is { } original ? ReadOrientation(original) : 0;

        // First, since setting this profile also replaces the ones stored inside it.
        if (image.GetProfile("8bim")?.ToByteArray() is { } resources)
        {
            var kept = RemovePhotoshopThumbnails(resources);
            if (kept.Length == 0)
                image.RemoveProfile("8bim");
            else if (!ReferenceEquals(kept, resources))
                image.SetProfile(new ImageProfile("8bim", kept));
        }

        if (image.GetProfile("exif")?.ToByteArray() is { } exif)
        {
            RefreshExif(exif, image.Width, image.Height, turnedUpright: true);
            image.SetProfile(new ImageProfile("exif", exif));
        }

        if (image.GetProfile("xmp")?.ToByteArray() is { } xmp)
        {
            // The encoder writes one picture, so no gain map or motion video follows it (V140-338).
            var refreshed = JpegContainerXmp.Update(
                RefreshXmp(xmp, image.Width, image.Height, turnedUpright: true, regions, orientation), gainMapLength: null, videoLength: 0);
            if (refreshed is null)
                image.RemoveProfile("xmp");
            else if (!ReferenceEquals(refreshed, xmp))
                image.SetProfile(new ImageProfile("xmp", refreshed));
        }

        if (JpegMetadataSegments.GetExtendedXmp(image) is { } extended)
        {
            var refreshed = JpegContainerXmp.Update(
                RefreshXmp(extended, image.Width, image.Height, turnedUpright: true, regions, orientation), gainMapLength: null, videoLength: 0);
            if (!ReferenceEquals(refreshed, extended))
                JpegMetadataSegments.SetExtendedXmp(image, refreshed);
        }

        // Camera makers' own JPEG segments, which are written back as they were read.
        foreach (var name in image.ProfileNames.Where(name => name.StartsWith("app", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            if (image.GetProfile(name)?.ToByteArray() is { } segment && ErasePictures(segment))
                image.RemoveProfile(name);
        }
    }

    /// <summary>
    /// True when a camera recorded the photo in its Adobe RGB mode and left the profile out:
    /// EXIF ColorSpace says uncalibrated and the interoperability index says "R03" (the DCF rule),
    /// or ColorSpace is 2, which some cameras write instead.
    /// </summary>
    internal static bool HasAdobeRgbHint(byte[]? exif)
    {
        if (exif is null)
            return false;

        var data = exif.AsSpan().StartsWith("Exif\0\0"u8) ? exif.AsSpan(6) : exif.AsSpan();
        var isLittleEndian = data.StartsWith("II*\0"u8);
        if (data.Length < 8 || (!isLittleEndian && !data.StartsWith("MM\0*"u8)))
            return false;

        var tiff = new TiffData(data, isLittleEndian);
        var details = tiff.GetNumber(tiff.ReadUInt32(4), 0x8769);
        var colorSpace = tiff.GetNumber(details, 0xA001);
        if (colorSpace == 2)
            return true;
        return colorSpace == 0xFFFF && tiff.ShortTextIs(tiff.GetNumber(details, 0xA005), 0x0001, "R03"u8);
    }

    /// <summary>The EXIF orientation (1 to 8), or 0 when the data doesn't say.</summary>
    internal static int ReadOrientation(byte[] exif)
    {
        var data = exif.AsSpan().StartsWith("Exif\0\0"u8) ? exif.AsSpan(6) : exif.AsSpan();
        var isLittleEndian = data.StartsWith("II*\0"u8);
        if (data.Length < 8 || (!isLittleEndian && !data.StartsWith("MM\0*"u8)))
            return 0;

        var tiff = new TiffData(data, isLittleEndian);
        return tiff.GetNumber(tiff.ReadUInt32(4), 0x0112) is var value and >= 1 and <= 8 ? (int)value : 0;
    }

    /// <summary>
    /// Changes the values where they are. Maker notes point at fixed positions in this data, so
    /// nothing may move and the length stays the same.
    /// </summary>
    internal static void RefreshExif(Span<byte> exif, uint width, uint height, bool turnedUpright)
    {
        ErasePictures(exif);

        var data = exif.StartsWith("Exif\0\0"u8) ? exif[6..] : exif;
        var isLittleEndian = data.StartsWith("II*\0"u8);
        if (data.Length < 8 || (!isLittleEndian && !data.StartsWith("MM\0*"u8)))
            return;

        var tiff = new TiffData(data, isLittleEndian);
        var main = tiff.ReadUInt32(4);
        tiff.SetNumber(main, 0x0100, width);
        tiff.SetNumber(main, 0x0101, height);
        if (turnedUpright)
            tiff.SetNumber(main, 0x0112, 1);

        var details = tiff.GetNumber(main, 0x8769);
        tiff.SetNumber(details, 0xA002, width);
        tiff.SetNumber(details, 0xA003, height);

        var interoperability = tiff.GetNumber(details, 0xA005);
        tiff.SetNumber(interoperability, 0x1001, width);
        tiff.SetNumber(interoperability, 0x1002, height);

        tiff.DetachThumbnails(main, details);
    }

    /// <summary>Returns the same array when nothing had to go.</summary>
    internal static byte[] RemovePhotoshopThumbnails(byte[] resources)
    {
        // 1033 is the old thumbnail format, 1036 the current one.
        var result = RemovePhotoshopResources(resources, (id, _) => id is 1033 or 1036);
        return ErasePictures(result) || result.Length != resources.Length ? result : resources;
    }

    /// <summary>Returns a copy without the resources that <paramref name="isUnwanted"/> picks by number and content.</summary>
    internal static byte[] RemovePhotoshopResources(byte[] resources, Func<int, byte[], bool> isUnwanted)
    {
        using var kept = new MemoryStream(resources.Length);
        var position = 0;
        while (TryReadPhotoshopResource(resources, position, out var id, out var content, out var end))
        {
            if (!isUnwanted(id, resources[content]))
                kept.Write(resources, position, end - position);
            position = end;
        }

        // The rest is padding, or damaged.
        kept.Write(resources, position, resources.Length - position);
        return kept.ToArray();
    }

    /// <summary>The content of the first resource with this number, or null.</summary>
    internal static byte[]? FindPhotoshopResource(byte[] resources, int id)
    {
        var position = 0;
        while (TryReadPhotoshopResource(resources, position, out var found, out var content, out var end))
        {
            if (found == id)
                return resources[content];
            position = end;
        }

        return null;
    }

    /// <summary>
    /// Puts <paramref name="content"/> in place of the resource with this number, at the end when
    /// there was none, or removes it when <paramref name="content"/> is null.
    /// </summary>
    internal static byte[] SetPhotoshopResource(byte[] resources, int id, byte[]? content)
    {
        using var result = new MemoryStream(resources.Length + (content?.Length ?? 0) + 12);
        var position = 0;
        var written = false;
        while (TryReadPhotoshopResource(resources, position, out var found, out _, out var end))
        {
            if (found != id)
                result.Write(resources, position, end - position);
            else if (!written && content is not null)
            {
                WritePhotoshopResource(result, id, content);
                written = true;
            }

            position = end;
        }

        if (!written && content is not null)
            WritePhotoshopResource(result, id, content);
        result.Write(resources, position, resources.Length - position);
        return result.ToArray();
    }

    // Signature, number, an empty name padded to two bytes, size, then the data padded to an even size.
    private static void WritePhotoshopResource(Stream destination, int id, byte[] content)
    {
        Span<byte> header = stackalloc byte[12];
        "8BIM"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt16BigEndian(header[4..], (ushort)id);
        header[6] = 0;
        header[7] = 0;
        BinaryPrimitives.WriteInt32BigEndian(header[8..], content.Length);
        destination.Write(header);
        destination.Write(content);
        if ((content.Length & 1) != 0)
            destination.WriteByte(0);
    }

    /// <summary>
    /// Returns the same array when nothing had to change, or null when the packet can't be read
    /// and holds a picture.
    /// </summary>
    /// <param name="regions">How the edit moved the picture; null leaves saved regions alone.</param>
    /// <param name="sourceOrientation">The orientation the regions were saved under; 0 reads it from the packet.</param>
    internal static byte[]? RefreshXmp(byte[] packet, uint width, uint height, bool turnedUpright, RegionMap? regions = null, int sourceOrientation = 0)
    {
        XDocument document;
        try
        {
            using var stream = new MemoryStream(packet, 0, packet.AsSpan().TrimEnd((byte)0).Length);
            document = BoundedXmlReader.Load(stream);
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException)
        {
            return ContainsEncodedPicture(packet) ? null : packet;
        }

        var stale = document.Root!.Descendants()
            .Where(element => element.Name == XmpBasic + "Thumbnails" ||
                              (!element.HasElements && IsEncodedPicture(element.Value)))
            .ToList();
        stale.ForEach(element => element.Remove());

        var stalePictures = document.Descendants().Attributes().Where(attribute => IsEncodedPicture(attribute.Value)).ToList();
        stalePictures.ForEach(attribute => attribute.Remove());

        var changed = stale.Count + stalePictures.Count > 0;
        if (regions is not null)
            changed |= XmpRegions.Move(document, regions, sourceOrientation, turnedUpright ? 1 : 0);

        var widthText = width.ToString(CultureInfo.InvariantCulture);
        var heightText = height.ToString(CultureInfo.InvariantCulture);

        // Only the picture's own description. Deeper ones describe the files it was made from.
        foreach (var description in document.Descendants(Rdf + "RDF").Elements())
        {
            changed |= Set(description, XmpExif + "PixelXDimension", widthText);
            changed |= Set(description, XmpExif + "PixelYDimension", heightText);
            changed |= Set(description, XmpTiff + "ImageWidth", widthText);
            changed |= Set(description, XmpTiff + "ImageLength", heightText);
            if (turnedUpright)
                changed |= Set(description, XmpTiff + "Orientation", "1");
        }

        return changed ? MetadataEditService.SerializeXmp(document) : packet;
    }

    /// <summary>
    /// Drops the longest values until the packet fits, so the short ones (title, keywords, rating)
    /// survive a move into a format with little room. Returns null when it can't be read.
    /// </summary>
    internal static byte[]? ShrinkXmp(byte[] packet, int maxLength)
    {
        try
        {
            using var stream = new MemoryStream(packet, 0, packet.AsSpan().TrimEnd((byte)0).Length);
            var document = BoundedXmlReader.Load(stream);
            var descriptions = document.Descendants(Rdf + "RDF").Elements().ToList();
            var longestFirst = descriptions.Elements().Select(element => (Node: (XObject)element, element.ToString(SaveOptions.DisableFormatting).Length))
                .Concat(descriptions.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration).Select(attribute => (Node: (XObject)attribute, attribute.Value.Length)))
                .OrderByDescending(item => item.Length)
                .ToList();

            var shorter = MetadataEditService.SerializeXmp(document);
            foreach (var (node, _) in longestFirst.TakeWhile(_ => shorter.Length > maxLength))
            {
                if (node is XElement element)
                    element.Remove();
                else
                    ((XAttribute)node).Remove();
                shorter = MetadataEditService.SerializeXmp(document);
            }

            return shorter.Length <= maxLength ? shorter : null;
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>
    /// Blanks every JPEG and PNG inside the data. Maker notes hold previews that no directory points
    /// to, and some makers alter the first byte, so the JPEG search starts at the second. A C2PA
    /// manifest's thumbnail can be a PNG (V140-357).
    /// </summary>
    internal static bool ErasePictures(Span<byte> data)
        => EraseJpegs(data) | ErasePngs(data);

    private static bool EraseJpegs(Span<byte> data)
    {
        ReadOnlySpan<byte> start = [0xD8, 0xFF];
        var deadEnds = new HashSet<int>();
        var erased = false;
        var position = 0;
        while (data[position..].IndexOf(start) is var next and >= 0)
        {
            var found = position + next;
            position = FindJpegEnd(data, found + 1, deadEnds);
            if (position < 0)
            {
                position = found + 1;
                continue;
            }

            data[Math.Max(found - 1, 0)..position].Clear();
            erased = true;
        }

        return erased;
    }

    // From the signature through IEND, or to the end of the data when a chunk runs past it.
    private static bool ErasePngs(Span<byte> data)
    {
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        var erased = false;
        var position = 0;
        while (data[position..].IndexOf(signature) is var next and >= 0)
        {
            var found = position + next;
            var end = found + signature.Length;
            while (end + 8 <= data.Length)
            {
                var chunkEnd = end + 12L + BinaryPrimitives.ReadUInt32BigEndian(data[end..]);
                if (chunkEnd > data.Length)
                {
                    end = data.Length;
                    break;
                }

                var isEnd = data.Slice(end + 4, 4).SequenceEqual("IEND"u8);
                end = (int)chunkEnd;
                if (isEnd)
                    break;
            }

            data[found..end].Clear();
            erased = true;
            position = end;
        }

        return erased;
    }

    internal static bool ContainsEncodedPicture(ReadOnlySpan<byte> text)
        => text.IndexOf("/9j/"u8) >= 0 || text.IndexOf("iVBORw0KGgo"u8) >= 0;

    /// <summary>True for Base64 text that starts like a JPEG or a PNG.</summary>
    private static bool IsEncodedPicture(string value)
    {
        var text = value.AsSpan().TrimStart();
        return text.StartsWith("/9j/", StringComparison.Ordinal) ||
               text.StartsWith("iVBORw0KGgo", StringComparison.Ordinal);
    }

    private static bool Set(XElement description, XName name, string value)
    {
        var changed = false;
        if (description.Attribute(name) is { } attribute && attribute.Value != value)
        {
            attribute.Value = value;
            changed = true;
        }

        if (description.Element(name) is { HasElements: false } element && element.Value != value)
        {
            element.Value = value;
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// Follows the segments from the first one after the start marker. Returns -1 unless they lead
    /// to picture data. <paramref name="deadEnds"/> keeps crafted data from being walked twice.
    /// </summary>
    private static int FindJpegEnd(ReadOnlySpan<byte> data, int position, HashSet<int> deadEnds)
    {
        var hasPicture = false;
        while (position + 1 < data.Length && data[position] == 0xFF)
        {
            var marker = data[position + 1];
            if (marker == 0xFF)
            {
                position++;
                continue;
            }

            if (marker == 0xD9 && hasPicture)
                return position + 2;

            if (marker is <= 0x01 or (>= 0xD0 and <= 0xD9) ||
                position + 4 > data.Length ||
                BinaryPrimitives.ReadUInt16BigEndian(data[(position + 2)..]) is var length && length < 2)
            {
                break;
            }

            if (!hasPicture && !deadEnds.Add(position))
                return -1;

            position += 2 + length;
            if (marker != 0xDA)
                continue;

            hasPicture = true;
            while (position + 1 < data.Length && !(data[position] == 0xFF && data[position + 1] is not (0x00 or 0xFF or (>= 0xD0 and <= 0xD7))))
                position++;
        }

        if (!hasPicture)
            return -1;

        return position + 1 >= data.Length ? data.Length : position;
    }

    private static bool TryReadPhotoshopResource(ReadOnlySpan<byte> data, int position, out int id, out Range content, out int end)
    {
        id = 0;
        content = default;
        end = position;

        // Signature (4), id (2), name with its length byte padded to an even size, data size (4).
        if (position + 12 > data.Length || !char.IsAsciiLetterOrDigit((char)data[position]))
            return false;

        id = BinaryPrimitives.ReadUInt16BigEndian(data[(position + 4)..]);
        var sizeAt = position + 6 + ((data[position + 6] + 2) & ~1);
        if (sizeAt + 4 > data.Length)
            return false;

        var size = BinaryPrimitives.ReadUInt32BigEndian(data[sizeAt..]);
        if (size > data.Length - sizeAt - 4)
            return false;

        content = new Range(sizeAt + 4, sizeAt + 4 + (int)size);
        end = Math.Min(sizeAt + 4 + (int)size + (int)(size & 1), data.Length);
        return true;
    }

    /// <summary>The directories inside EXIF data. Every read and write is checked against its length.</summary>
    private readonly ref struct TiffData
    {
        private readonly Span<byte> _data;
        private readonly bool _isLittleEndian;

        public TiffData(Span<byte> data, bool isLittleEndian)
        {
            _data = data;
            _isLittleEndian = isLittleEndian;
        }

        public uint ReadUInt32(int offset)
            => _isLittleEndian
                ? BinaryPrimitives.ReadUInt32LittleEndian(_data[offset..])
                : BinaryPrimitives.ReadUInt32BigEndian(_data[offset..]);

        /// <summary>
        /// True when a text tag of up to four bytes, stored in its entry, starts with
        /// <paramref name="expected"/>. Writers use ASCII or UNDEFINED for it.
        /// </summary>
        public bool ShortTextIs(uint directory, ushort tag, ReadOnlySpan<byte> expected)
        {
            const ushort AsciiType = 2;
            const ushort UndefinedType = 7;
            var entry = FindEntry(directory, tag);
            if (entry <= 0 || ReadUInt16(entry + 2) is not (AsciiType or UndefinedType))
                return false;

            var count = ReadUInt32(entry + 4);
            return count >= expected.Length && count <= 4 && _data.Slice(entry + 8, expected.Length).SequenceEqual(expected);
        }

        /// <summary>Returns the first value of a tag, or 0 when the directory doesn't have it.</summary>
        public uint GetNumber(uint directory, ushort tag)
            => FindEntry(directory, tag) is var entry and > 0
                ? GetNumberAt(entry, 0)
                : 0;

        public void SetNumber(uint directory, ushort tag, uint value)
        {
            var entry = FindEntry(directory, tag);
            if (entry <= 0 || ReadUInt32(entry + 4) != 1)
                return;

            var type = ReadUInt16(entry + 2);
            if (type == ShortType && value <= ushort.MaxValue)
            {
                WriteUInt16(entry + 8, (ushort)value);
            }
            else if (type is ShortType or LongType)
            {
                WriteUInt16(entry + 2, LongType);
                WriteUInt32(entry + 8, value);
            }
        }

        /// <summary>
        /// Blanks the pictures the second and later directories describe, then cuts those
        /// directories off.
        /// </summary>
        public void DetachThumbnails(uint main, uint details)
        {
            var count = CountEntries(main);
            var nextAt = (long)main + 2 + count * 12L;
            if (count == 0 || nextAt + 4 > _data.Length)
                return;

            var directory = ReadUInt32((int)nextAt);
            for (var i = 0; i < 8 && directory != main && CountEntries(directory) is var entries and > 0; i++)
            {
                // Tag 0x0201 points at a JPEG, 0x0111 at the strips of a plain picture.
                Blank(directory, 0x0201, 0x0202, main, details);
                Blank(directory, 0x0111, 0x0117, main, details);

                var followingAt = (long)directory + 2 + entries * 12L;
                directory = followingAt + 4 <= _data.Length ? ReadUInt32((int)followingAt) : 0;
            }

            WriteUInt32((int)nextAt, 0);
        }

        private void Blank(uint directory, ushort offsetTag, ushort lengthTag, uint main, uint details)
        {
            var offsetEntry = FindEntry(directory, offsetTag);
            var lengthEntry = FindEntry(directory, lengthTag);
            if (offsetEntry <= 0 || lengthEntry <= 0)
                return;

            var pieces = Math.Min(ReadUInt32(offsetEntry + 4), ReadUInt32(lengthEntry + 4));
            for (var i = 0; i < pieces && i < MaxThumbnailStrips; i++)
            {
                long start = GetNumberAt(offsetEntry, i);
                var end = Math.Min(start + GetNumberAt(lengthEntry, i), _data.Length);

                // A damaged file can point its thumbnail at the tags this edit has to keep.
                if (start >= 8 && start < end && !Overlaps(start, end, main) && !Overlaps(start, end, details))
                    _data[(int)start..(int)end].Clear();
            }
        }

        private bool Overlaps(long start, long end, uint directory)
            => start < directory + 6L + CountEntries(directory) * 12L && end > directory;

        private int CountEntries(uint directory)
        {
            if (directory < 8 || directory + 2L > _data.Length)
                return 0;

            var count = ReadUInt16((int)directory);
            return directory + 2L + count * 12L <= _data.Length ? count : 0;
        }

        private int FindEntry(uint directory, ushort tag)
        {
            var count = CountEntries(directory);
            for (var i = 0; i < count; i++)
            {
                var entry = (int)directory + 2 + i * 12;
                if (ReadUInt16(entry) == tag)
                    return entry;
            }

            return -1;
        }

        private uint GetNumberAt(int entry, int index)
        {
            var type = ReadUInt16(entry + 2);
            if (type is not (ShortType or LongType))
                return 0;

            var size = type == ShortType ? 2 : 4;
            var isInline = ReadUInt32(entry + 4) * (long)size <= 4;
            var offset = (isInline ? entry + 8 : ReadUInt32(entry + 8)) + (long)index * size;
            if (offset + size > _data.Length)
                return 0;

            return type == ShortType ? ReadUInt16((int)offset) : ReadUInt32((int)offset);
        }

        private ushort ReadUInt16(int offset)
            => _isLittleEndian
                ? BinaryPrimitives.ReadUInt16LittleEndian(_data[offset..])
                : BinaryPrimitives.ReadUInt16BigEndian(_data[offset..]);

        private void WriteUInt16(int offset, ushort value)
        {
            if (_isLittleEndian)
                BinaryPrimitives.WriteUInt16LittleEndian(_data[offset..], value);
            else
                BinaryPrimitives.WriteUInt16BigEndian(_data[offset..], value);
        }

        private void WriteUInt32(int offset, uint value)
        {
            if (_isLittleEndian)
                BinaryPrimitives.WriteUInt32LittleEndian(_data[offset..], value);
            else
                BinaryPrimitives.WriteUInt32BigEndian(_data[offset..], value);
        }
    }
}
