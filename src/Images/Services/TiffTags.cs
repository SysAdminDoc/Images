using System.Buffers.Binary;
using System.IO;

namespace Images.Services;

/// <summary>
/// Moves the tags of TIFF and camera RAW files in and out of the EXIF form that every other format
/// uses. The codec reads only a few of them, as text, and writes none back, so an edit would lose
/// the camera, capture date and location, and "remove location" would call the file clean.
/// </summary>
internal static class TiffTags
{
    private const ushort SubfileTypeTag = 254;
    private const ushort BitsPerSampleTag = 258;
    private const ushort SubDirectoriesTag = 330;
    private const ushort SampleFormatTag = 339;
    private const ushort ExifDirectoryTag = 34665;
    private const ushort GpsDirectoryTag = 34853;
    private const ushort PhotoshopLayersTag = 37724;
    private const ushort MakerNoteTag = 37500;
    private const ushort InteroperabilityDirectoryTag = 40965;
    private const ushort LongType = 4;
    private const ushort LongestClassicType = 13;
    private const ushort BigDirectoryType = 18;
    private const int MaxEntries = 4096;
    private const int MaxPages = 65536;
    private const int MaxBlockBytes = 64 * 1024 * 1024;

    // Size, layout and coding of the pixels, and the profiles the codec does carry (XMP, IPTC,
    // Photoshop, ICC). The writer sets these itself.
    private static readonly HashSet<ushort> CodecTags =
    [
        254, 255, 256, 257, 258, 259, 262, 263, 264, 265, 266, 273, 274, 277, 278, 279, 280, 281, 282, 283, 284,
        288, 289, 290, 291, 292, 293, 296, 297, 301, 317, 318, 319, 320, 321, 322, 323, 324, 325, 326, 327, 328,
        330, 332, 333, 334, 336, 337, 338, 339, 340, 341, 342, 343, 344, 345, 346, 347, 351,
        512, 513, 514, 515, 517, 518, 519, 520, 521, 529, 530, 531, 532, 559, 700,
        33723, 34377, 34675, 37724
    ];

    // Where each pixel lies on a map. Wrong as soon as the picture is cropped or turned.
    private static readonly HashSet<ushort> MapTags = [33550, 33922, 34264, 34735, 34736, 34737];

    // Description, make, model, software, date, artist and copyright. The rest of a RAW file's main
    // directory describes its sensor data.
    private static readonly HashSet<ushort> RawTags = [270, 271, 272, 305, 306, 315, 33432, ExifDirectoryTag, GpsDirectoryTag];

    private static ReadOnlySpan<byte> ExifPrefix => "Exif\0\0"u8;

    private sealed record Entry(ushort Tag, ushort Type, byte[] Value)
    {
        /// <summary>The directory this entry points to. It replaces the value.</summary>
        public List<Entry>? Directory { get; init; }

        /// <summary>The entry exactly as it's stored in the file that is being written.</summary>
        public byte[]? Stored { get; init; }
    }

    private readonly record struct Field(ushort Tag, ushort Type, long Count, long Position, long ValuePosition, long Length);

    /// <summary>One EXIF block for every page. It's empty for a page without tags of its own.</summary>
    public static List<byte[]> Read(Stream tiff)
    {
        var blocks = new List<byte[]>();
        if (TiffFile.Open(tiff) is { } file)
        {
            foreach (var page in file.ReadPages())
                blocks.Add(Build(file.ReadTags(page, field => IsOwnTag(field) && !MapTags.Contains(field.Tag)), file.IsLittleEndian));
        }

        return blocks;
    }

    /// <summary>
    /// The EXIF block of a camera RAW file, without the maker's notes and anything about the sensor.
    /// Returns null for a RAW type whose tags can't be found.
    /// </summary>
    public static byte[]? ReadRaw(Stream raw)
    {
        var header = new byte[92];
        raw.Position = 0;
        var length = raw.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        if (length < header.Length)
            return null;

        if (header.AsSpan(4, 8).SequenceEqual("ftypcrx "u8))
            return ReadCanonRaw(raw);

        if (header.AsSpan().StartsWith("FUJIFILM"u8))
        {
            // It holds a full JPEG that carries the tags.
            raw.Position = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(84));
            return JpegMetadataSegments.ReadExif(raw) ?? [];
        }

        if (TiffFile.Open(raw, anyVersion: true) is not { } file)
            return null;

        if (file.ReadPages().FirstOrDefault() is not { } main)
            return null;
        return Build(WithoutMakerNote(file.ReadTags(main, field => RawTags.Contains(field.Tag))), file.IsLittleEndian);
    }

    // The main, EXIF and GPS directories are three small TIFF files inside a Canon box.
    private static byte[]? ReadCanonRaw(Stream raw)
    {
        var boxes = MediaBox.Read(raw, 0, raw.Length)
            .Where(box => box.Type == "moov")
            .SelectMany(movie => MediaBox.Read(raw, movie.Start, movie.End))
            .Where(box => box.Type == "uuid")
            .SelectMany(box => MediaBox.Read(raw, box.Start + 16, box.End))
            .Where(box => box.Type is "CMT1" or "CMT2" or "CMT4")
            .DistinctBy(box => box.Type)
            .ToDictionary(box => box.Type, box => box.ReadContent(raw));
        if (!boxes.TryGetValue("CMT1", out var main) || TiffFile.Open(new MemoryStream(main)) is not { } file)
            return null;

        var entries = ReadPart(main, field => RawTags.Contains(field.Tag));
        if (boxes.TryGetValue("CMT2", out var details))
            entries.Add(new Entry(ExifDirectoryTag, LongType, []) { Directory = ReadPart(details, _ => true) });
        if (boxes.TryGetValue("CMT4", out var gps))
            entries.Add(new Entry(GpsDirectoryTag, LongType, []) { Directory = ReadPart(gps, _ => true) });
        return Build(WithoutMakerNote(entries), file.IsLittleEndian);

        static List<Entry> ReadPart(byte[] part, Func<Field, bool> isWanted)
            => TiffFile.Open(new MemoryStream(part)) is { } file && file.ReadPages().FirstOrDefault() is { } page
                ? file.ReadTags(page, isWanted)
                : [];
    }

    // Numbers below the first TIFF tag belong in a GPS directory. Anywhere else they mean something different.
    private static bool IsOwnTag(Field field) => field.Tag >= SubfileTypeTag && !CodecTags.Contains(field.Tag);

    private static List<Entry> WithoutMakerNote(List<Entry> entries)
    {
        foreach (var directory in entries.Select(entry => entry.Directory).OfType<List<Entry>>())
            directory.RemoveAll(entry => entry.Tag == MakerNoteTag);
        return entries;
    }

    /// <summary>
    /// Replaces the tags of each page with the ones from its EXIF block. A page whose block is null
    /// stays as the codec wrote it.
    /// </summary>
    public static void Write(Stream tiff, IReadOnlyList<byte[]?> blocks)
    {
        var file = TiffFile.Open(tiff) ?? throw new InvalidDataException("The TIFF writer returned an unknown format.");
        var pointer = file.FirstPointer;
        foreach (var block in blocks)
        {
            if (file.ReadDirectory(pointer) is not { } page)
                throw new InvalidDataException("The TIFF writer left out a page.");

            if (block is null)
            {
                pointer = page.NextPointer;
                continue;
            }

            var kept = page.Fields.Where(field => CodecTags.Contains(field.Tag))
                .Select(field => new Entry(field.Tag, field.Type, []) { Stored = file.ReadEntry(field) });
            var entries = kept.Concat(Parse(block, file.IsLittleEndian)).OrderBy(entry => entry.Tag).ToList();
            var start = file.WriteDirectory(entries, file.ReadOffset(page.NextPointer), out var nextPointer);
            file.WriteOffset(pointer, start);
            pointer = nextPointer;
        }
    }

    /// <summary>Drops the longest values until the block fits, because a JPEG has room for only 64 KB.</summary>
    public static byte[] Shrink(byte[] block, int maxLength)
    {
        var isLittleEndian = block.AsSpan(ExifPrefix.Length).StartsWith("II"u8);
        var entries = Parse(block, isLittleEndian);
        while (block.Length > maxLength)
        {
            var directories = entries.Select(entry => entry.Directory).OfType<List<Entry>>().Prepend(entries).ToList();
            var (directory, longest) = directories
                .SelectMany(directory => directory, (directory, entry) => (directory, entry))
                .MaxBy(item => item.entry.Value.Length);
            if (longest is null || longest.Value.Length == 0)
                return [];
            directory.Remove(longest);
            block = Build(entries, isLittleEndian);
        }

        return block;
    }

    /// <summary>True when a page has a position on a map.</summary>
    public static bool HasMapPosition(Stream tiff)
        => TiffFile.Open(tiff) is { } file && file.ReadPages().Any(page => page.Any(field => MapTags.Contains(field.Tag)));

    /// <summary>
    /// True when the file holds something that would be lost or changed by writing its pages again:
    /// Photoshop layers, a map position, pictures below a page that aren't just smaller copies, or
    /// samples the codec converts.
    /// </summary>
    public static bool HoldsMoreThanPages(Stream tiff)
    {
        if (TiffFile.Open(tiff) is not { } file)
            return false;

        foreach (var page in file.ReadPages())
        {
            var fields = page.DistinctBy(field => field.Tag).ToDictionary(field => field.Tag);
            if (fields.ContainsKey(PhotoshopLayersTag) || fields.Keys.Any(MapTags.Contains))
                return true;

            if (fields.TryGetValue(SubDirectoriesTag, out var children) &&
                file.ReadNumbers(children).Any(offset => !file.IsSmallerCopy(offset)))
            {
                return true;
            }

            var bits = fields.TryGetValue(BitsPerSampleTag, out var depth) ? file.ReadNumbers(depth).DefaultIfEmpty(1).Max() : 1;
            var isSupported = !fields.TryGetValue(SampleFormatTag, out var format)
                ? bits <= 16
                : file.ReadNumbers(format).All(value => value switch
                {
                    1 or 4 => bits <= 16,
                    3 => bits == 32,
                    _ => false
                });
            if (!isSupported)
                return true;
        }

        return false;
    }

    private static List<Entry> Parse(byte[] block, bool isLittleEndian)
    {
        var data = block.AsSpan().StartsWith(ExifPrefix) ? block[ExifPrefix.Length..] : block;
        if (TiffFile.Open(new MemoryStream(data)) is not { } file || file.ReadPages().FirstOrDefault() is not { } page)
            return [];

        var entries = file.ReadTags(page, IsOwnTag);
        if (file.IsLittleEndian != isLittleEndian)
            SwapBytes(entries);
        return entries;
    }

    private static void SwapBytes(List<Entry> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.Directory is not null)
                SwapBytes(entry.Directory);

            // A fraction is two numbers of four bytes.
            var size = entry.Type is 5 or 10 ? 4 : GetTypeLength(entry.Type);
            for (var i = 0; size > 1 && i + size <= entry.Value.Length; i += size)
                entry.Value.AsSpan(i, size).Reverse();
        }
    }

    private static byte[] Build(List<Entry> entries, bool isLittleEndian)
    {
        if (entries.Count == 0)
            return [];

        var tiff = new MemoryStream();
        tiff.Write(isLittleEndian ? "II*\0\0\0\0\0"u8 : "MM\0*\0\0\0\0"u8);
        var file = TiffFile.Open(tiff)!;
        file.WriteOffset(file.FirstPointer, file.WriteDirectory(entries.OrderBy(entry => entry.Tag).ToList(), next: 0, out _));
        return [.. ExifPrefix, .. tiff.ToArray()];
    }

    private static int GetTypeLength(ushort type) => type switch
    {
        1 or 2 or 6 or 7 => 1,
        3 or 8 => 2,
        4 or 9 or 11 or 13 => 4,
        5 or 10 or 12 or 16 or 17 or 18 => 8,
        _ => 0
    };

    /// <summary>
    /// A TIFF or BigTIFF file. Offsets and lengths come from the file, so each is checked against
    /// its size, and an entry that points outside is skipped.
    /// </summary>
    private sealed class TiffFile
    {
        private readonly Stream _stream;
        private readonly bool _isBig;

        private TiffFile(Stream stream, bool isLittleEndian, bool isBig)
        {
            _stream = stream;
            IsLittleEndian = isLittleEndian;
            _isBig = isBig;
        }

        public bool IsLittleEndian { get; }

        public long FirstPointer => _isBig ? 8 : 4;

        private int OffsetLength => _isBig ? 8 : 4;

        private int EntryLength => _isBig ? 20 : 12;

        private int CountLength => _isBig ? 8 : 2;

        /// <summary>RAW files use this layout with a version number of their own.</summary>
        public static TiffFile? Open(Stream stream, bool anyVersion = false)
        {
            Span<byte> header = stackalloc byte[4];
            stream.Position = 0;
            if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
                return null;

            var isLittleEndian = header.StartsWith("II"u8);
            if (!isLittleEndian && !header.StartsWith("MM"u8))
                return null;

            var version = isLittleEndian
                ? BinaryPrimitives.ReadUInt16LittleEndian(header[2..])
                : BinaryPrimitives.ReadUInt16BigEndian(header[2..]);
            return version is 42 or 43 || anyVersion ? new TiffFile(stream, isLittleEndian, version == 43) : null;
        }

        public IEnumerable<List<Field>> ReadPages()
        {
            var seen = new HashSet<long>();
            var pointer = FirstPointer;
            while (seen.Count < MaxPages && seen.Add(ReadOffset(pointer)) && ReadDirectory(pointer) is { } page)
            {
                yield return page.Fields;
                pointer = page.NextPointer;
            }
        }

        /// <summary>Returns null when the pointer doesn't lead to a directory.</summary>
        public (List<Field> Fields, long NextPointer)? ReadDirectory(long pointer)
        {
            var start = ReadOffset(pointer);
            if (start <= 0 || start + CountLength > _stream.Length)
                return null;

            var count = _isBig ? ReadOffset(start) : (long)ReadNumber(start, 2);
            var end = start + CountLength + count * EntryLength;
            if (count is <= 0 or > MaxEntries || end + OffsetLength > _stream.Length)
                return null;

            var fields = new List<Field>();
            for (var position = start + CountLength; position < end; position += EntryLength)
            {
                var type = (ushort)ReadNumber(position + 2, 2);
                var values = _isBig ? ReadOffset(position + 4) : (long)ReadNumber(position + 4, 4);
                if (values < 0 || values > _stream.Length)
                    continue;

                var length = values * GetTypeLength(type);
                var valuePosition = position + 4 + OffsetLength;
                if (length > OffsetLength)
                    valuePosition = ReadOffset(valuePosition);
                if (length > 0 && valuePosition > 0 && valuePosition <= _stream.Length - length)
                    fields.Add(new Field((ushort)ReadNumber(position, 2), type, values, position, valuePosition, length));
            }

            return (fields, end);
        }

        public List<Entry> ReadTags(List<Field> fields, Func<Field, bool> isWanted)
        {
            var remaining = (long)MaxBlockBytes;
            return ReadTags(fields, isWanted, depth: 0, ref remaining);
        }

        private List<Entry> ReadTags(List<Field> fields, Func<Field, bool> isWanted, int depth, ref long remaining)
        {
            var entries = new List<Entry>();
            foreach (var field in fields.Where(isWanted).DistinctBy(field => field.Tag))
            {
                if (field.Tag is ExifDirectoryTag or GpsDirectoryTag or InteroperabilityDirectoryTag)
                {
                    if (depth < 2 && ReadDirectory(field.ValuePosition) is { } directory)
                        entries.Add(new Entry(field.Tag, LongType, []) { Directory = ReadTags(directory.Fields, _ => true, depth + 1, ref remaining) });
                }
                // Only BigTIFF has the types with 8-byte numbers.
                else if (field.Type <= LongestClassicType)
                {
                    remaining -= field.Length;
                    if (remaining < 0)
                        throw new InvalidOperationException("The metadata in this file is too large to read safely.");
                    entries.Add(new Entry(field.Tag, field.Type, ReadBytes(field.ValuePosition, (int)field.Length)));
                }
            }

            return entries;
        }

        public byte[] ReadEntry(Field field) => ReadBytes(field.Position, EntryLength);

        public List<long> ReadNumbers(Field field)
        {
            var size = GetTypeLength(field.Type);
            var numbers = new List<long>();
            for (var i = 0; size is 2 or 4 or 8 && i < Math.Min(field.Count, MaxEntries); i++)
                numbers.Add((long)ReadNumber(field.ValuePosition + i * size, size));
            return numbers;
        }

        /// <summary>True for a directory that says its picture is a reduced copy of another one.</summary>
        public bool IsSmallerCopy(long directory)
        {
            if (directory <= 0 || directory + CountLength > _stream.Length)
                return true;

            var count = Math.Min(_isBig ? ReadOffset(directory) : (long)ReadNumber(directory, 2), MaxEntries);
            for (var i = 0; i < count; i++)
            {
                var position = directory + CountLength + (long)i * EntryLength;
                if (position + EntryLength > _stream.Length)
                    return true;
                if (ReadNumber(position, 2) == SubfileTypeTag)
                    return (ReadNumber(position + 4 + OffsetLength, 4) & 1) == 1;
            }

            return false;
        }

        /// <summary>Adds a directory at the end of the file, with its longer values right behind it.</summary>
        public long WriteDirectory(List<Entry> entries, long next, out long nextPointer)
        {
            var start = Reserve(CountLength + entries.Count * EntryLength + OffsetLength);
            WriteNumber(start, (ulong)entries.Count, CountLength);
            var position = start + CountLength;
            foreach (var entry in entries)
            {
                if (entry.Stored is not null)
                {
                    WriteBytes(position, entry.Stored);
                }
                else
                {
                    var type = entry.Directory is null ? entry.Type : _isBig ? BigDirectoryType : LongType;
                    var count = entry.Directory is null ? entry.Value.Length / GetTypeLength(entry.Type) : 1;
                    WriteNumber(position, entry.Tag, 2);
                    WriteNumber(position + 2, type, 2);
                    WriteNumber(position + 4, (ulong)count, OffsetLength);

                    var valuePosition = position + 4 + OffsetLength;
                    if (entry.Directory is not null)
                    {
                        WriteOffset(valuePosition, WriteDirectory(entry.Directory, next: 0, out _));
                    }
                    else if (entry.Value.Length <= OffsetLength)
                    {
                        WriteBytes(valuePosition, entry.Value);
                    }
                    else
                    {
                        var stored = Reserve(entry.Value.Length);
                        WriteBytes(stored, entry.Value);
                        WriteOffset(valuePosition, stored);
                    }
                }

                position += EntryLength;
            }

            nextPointer = position;
            WriteOffset(nextPointer, next);
            return start;
        }

        /// <summary>Returns the start of an empty area at the end of the file. It has to be even.</summary>
        private long Reserve(long length)
        {
            var start = _stream.Length + (_stream.Length & 1);
            _stream.SetLength(start + length);
            return start;
        }

        public long ReadOffset(long position) => (long)ReadNumber(position, OffsetLength);

        public void WriteOffset(long position, long offset)
        {
            if (!_isBig && offset > uint.MaxValue)
                throw new InvalidOperationException("The file would grow past 4 GB, which this TIFF type can't hold.");
            WriteNumber(position, (ulong)offset, OffsetLength);
        }

        private ulong ReadNumber(long position, int length)
        {
            Span<byte> bytes = stackalloc byte[8];
            bytes.Clear();
            if (position < 0 || position + length > _stream.Length)
                return 0;

            _stream.Position = position;
            if (IsLittleEndian)
            {
                _stream.ReadExactly(bytes[..length]);
                return BinaryPrimitives.ReadUInt64LittleEndian(bytes);
            }

            _stream.ReadExactly(bytes[^length..]);
            return BinaryPrimitives.ReadUInt64BigEndian(bytes);
        }

        private void WriteNumber(long position, ulong value, int length)
        {
            Span<byte> bytes = stackalloc byte[8];
            _stream.Position = position;
            if (IsLittleEndian)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
                _stream.Write(bytes[..length]);
            }
            else
            {
                BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
                _stream.Write(bytes[^length..]);
            }
        }

        private byte[] ReadBytes(long position, int length)
        {
            var bytes = new byte[length];
            _stream.Position = position;
            _stream.ReadExactly(bytes);
            return bytes;
        }

        private void WriteBytes(long position, byte[] bytes)
        {
            _stream.Position = position;
            _stream.Write(bytes);
        }
    }
}
