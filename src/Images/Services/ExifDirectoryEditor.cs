using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Images.Services;

/// <summary>One EXIF value: its TIFF type, how many items it has, and its bytes in big-endian order.</summary>
internal sealed record ExifValue(ushort Type, uint Count, byte[] Data)
{
    public const ushort ByteType = 1;
    public const ushort AsciiType = 2;
    public const ushort ShortType = 3;
    public const ushort LongType = 4;
    public const ushort RationalType = 5;
    public const ushort SignedRationalType = 10;

    public static ExifValue Text(string text)
    {
        byte[] data = [.. Encoding.UTF8.GetBytes(text), 0];
        return new ExifValue(AsciiType, (uint)data.Length, data);
    }

    public static ExifValue Bytes(params byte[] values) => new(ByteType, (uint)values.Length, values);

    public static ExifValue Long(uint value)
    {
        var data = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(data, value);
        return new ExifValue(LongType, 1, data);
    }

    public static ExifValue Rationals(params (uint Numerator, uint Denominator)[] values)
    {
        var data = new byte[values.Length * 8];
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(i * 8), values[i].Numerator);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(i * 8 + 4), values[i].Denominator);
        }

        return new ExifValue(RationalType, (uint)values.Length, data);
    }

    /// <summary>The text of an ASCII value, without its closing zero.</summary>
    public string? AsText() => Type == AsciiType ? Encoding.UTF8.GetString(Data).TrimEnd('\0').Trim() : null;

    /// <summary>
    /// Each rational as a number, whether the file stored it unsigned (type 5) or signed (type 10).
    /// A zero denominator gives a value that isn't a number.
    /// </summary>
    public double[] AsNumbers()
        => Type is not (RationalType or SignedRationalType)
            ? []
            : Enumerable.Range(0, Data.Length / 8)
                .Select(i => Type == SignedRationalType
                    ? BinaryPrimitives.ReadInt32BigEndian(Data.AsSpan(i * 8)) / (double)BinaryPrimitives.ReadInt32BigEndian(Data.AsSpan(i * 8 + 4))
                    : BinaryPrimitives.ReadUInt32BigEndian(Data.AsSpan(i * 8)) / (double)BinaryPrimitives.ReadUInt32BigEndian(Data.AsSpan(i * 8 + 4)))
                .ToArray();

    public bool SameAs(ExifValue other) => Type == other.Type && Count == other.Count && Data.AsSpan().SequenceEqual(other.Data);

    /// <summary>The size of the unit whose byte order the file decides.</summary>
    internal static int UnitSize(ushort type) => type switch
    {
        3 or 8 => 2,
        4 or 5 or 9 or 10 or 11 => 4,
        12 => 8,
        _ => 1
    };

    internal static int ItemSize(ushort type) => type switch
    {
        3 or 8 => 2,
        4 or 9 or 11 => 4,
        5 or 10 or 12 => 8,
        _ => 1
    };
}

/// <summary>The EXIF directories a JPEG's metadata is kept in.</summary>
internal enum ExifDirectory
{
    Main,
    Details,
    Location
}

/// <summary>
/// Changes entries of a JPEG's EXIF data without moving anything. Maker notes and thumbnails
/// point at fixed places, so a changed directory and its new values are added at the end and the
/// pointer to the directory is all that changes in place.
/// </summary>
internal static class ExifDirectoryEditor
{
    private const ushort DetailsPointer = 0x8769;
    private const ushort LocationPointer = 0x8825;
    private static readonly byte[] Header = "Exif\0\0"u8.ToArray();

    private sealed record Entry(ushort Tag, ushort Type, uint Count, byte[] Field);

    /// <summary>The value of one entry, or null when the data doesn't have it.</summary>
    internal static ExifValue? Read(byte[]? exif, ExifDirectory directory, ushort tag)
    {
        if (exif is null || !TryOpen(exif, out var tiff, out var little))
            return null;

        try
        {
            var offset = DirectoryOffset(tiff, little, directory);
            if (offset is null)
                return null;

            var entry = ReadDirectory(tiff, little, offset.Value).Entries.Find(entry => entry.Tag == tag);
            return entry is null ? null : ValueOf(tiff, little, entry);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>
    /// Sets each entry to its value, or removes it when the value is null. Returns the same array
    /// when nothing changes, and null when there was no EXIF data and nothing has to be added.
    /// Throws <see cref="InvalidDataException"/> for data it can't follow.
    /// </summary>
    internal static byte[]? Apply(byte[]? exif, IReadOnlyList<(ExifDirectory Directory, ushort Tag, ExifValue? Value)> changes)
    {
        if (exif is null)
        {
            if (changes.All(change => change.Value is null))
                return null;

            // A little-endian header and an empty main directory.
            exif = [.. Header, .. "II*\0"u8, 8, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        }

        if (!TryOpen(exif, out var original, out var little))
            throw new InvalidDataException("The EXIF data has no TIFF header.");

        var tiff = new List<byte>(original.ToArray());
        var mainOffset = ReadUInt32(original, 4, little);
        var main = ReadDirectory(original, little, mainOffset);
        var mainChanges = changes.Where(change => change.Directory == ExifDirectory.Main).Select(change => (change.Tag, change.Value)).ToList();
        var changed = false;

        foreach (var (directory, pointer) in new[] { (ExifDirectory.Details, DetailsPointer), (ExifDirectory.Location, LocationPointer) })
        {
            var wanted = changes.Where(change => change.Directory == directory).Select(change => (change.Tag, change.Value)).ToList();
            if (wanted.Count == 0)
                continue;

            var offset = main.Entries.Find(entry => entry.Tag == pointer) is { } link ? ReadUInt32(link.Field, 0, little) : (uint?)null;
            var (entries, next) = offset is null ? (new List<Entry>(), 0u) : ReadDirectory(original, little, offset.Value);
            if (!Change(tiff, original, little, entries, wanted))
                continue;

            changed = true;
            // A location directory with nothing left in it goes; the photo then has no location.
            mainChanges.Add(entries.Count == 0 && directory == ExifDirectory.Location
                ? (pointer, null)
                : (pointer, ExifValue.Long(WriteDirectory(tiff, little, entries, next))));
        }

        if (Change(tiff, original, little, main.Entries, mainChanges))
        {
            changed = true;
            var at = WriteDirectory(tiff, little, main.Entries, main.Next);
            var pointer = new byte[4];
            WriteUInt32(pointer, 0, at, little);
            for (var i = 0; i < 4; i++)
                tiff[4 + i] = pointer[i];
        }

        return changed ? [.. Header, .. tiff] : exif;
    }

    private static bool TryOpen(byte[] exif, out ReadOnlySpan<byte> tiff, out bool little)
    {
        tiff = exif.AsSpan().StartsWith(Header) ? exif.AsSpan(Header.Length) : exif;
        little = tiff.StartsWith("II*\0"u8);
        return tiff.Length >= 8 && (little || tiff.StartsWith("MM\0*"u8));
    }

    private static uint? DirectoryOffset(ReadOnlySpan<byte> tiff, bool little, ExifDirectory directory)
    {
        var main = ReadUInt32(tiff, 4, little);
        if (directory == ExifDirectory.Main)
            return main;

        var pointer = directory == ExifDirectory.Details ? DetailsPointer : LocationPointer;
        return ReadDirectory(tiff, little, main).Entries.Find(entry => entry.Tag == pointer) is { } link
            ? ReadUInt32(link.Field, 0, little)
            : null;
    }

    /// <summary>Applies the changes to the entry list, adding new values at the end of the data. False when nothing changed.</summary>
    private static bool Change(
        List<byte> tiff,
        ReadOnlySpan<byte> original,
        bool little,
        List<Entry> entries,
        IEnumerable<(ushort Tag, ExifValue? Value)> changes)
    {
        var changed = false;
        foreach (var (tag, value) in changes)
        {
            var index = entries.FindIndex(entry => entry.Tag == tag);
            if (index >= 0 && value is not null && ValueOf(original, little, entries[index]).SameAs(value))
                continue;
            if (index < 0 && value is null)
                continue;

            changed = true;
            if (index >= 0)
                entries.RemoveAt(index);
            if (value is not null)
                entries.Add(new Entry(tag, value.Type, value.Count, Place(tiff, little, value)));
        }

        entries.Sort((left, right) => left.Tag.CompareTo(right.Tag));
        return changed;
    }

    /// <summary>The four bytes of an entry's value field: the value itself when it fits, or where it was added.</summary>
    private static byte[] Place(List<byte> tiff, bool little, ExifValue value)
    {
        var data = InFileOrder(value.Data, value.Type, little);
        var field = new byte[4];
        if (data.Length <= 4)
        {
            data.CopyTo(field, 0);
            return field;
        }

        Align(tiff);
        WriteUInt32(field, 0, (uint)tiff.Count, little);
        tiff.AddRange(data);
        return field;
    }

    private static uint WriteDirectory(List<byte> tiff, bool little, List<Entry> entries, uint next)
    {
        Align(tiff);
        var at = (uint)tiff.Count;
        var directory = new byte[2 + entries.Count * 12 + 4];
        WriteUInt16(directory, 0, (ushort)entries.Count, little);
        for (var i = 0; i < entries.Count; i++)
        {
            var position = 2 + i * 12;
            WriteUInt16(directory, position, entries[i].Tag, little);
            WriteUInt16(directory, position + 2, entries[i].Type, little);
            WriteUInt32(directory, position + 4, entries[i].Count, little);
            entries[i].Field.CopyTo(directory, position + 8);
        }

        WriteUInt32(directory, directory.Length - 4, next, little);
        tiff.AddRange(directory);
        return at;
    }

    private static (List<Entry> Entries, uint Next) ReadDirectory(ReadOnlySpan<byte> tiff, bool little, uint offset)
    {
        if (offset < 8 || offset + 2L > tiff.Length)
            throw new InvalidDataException("An EXIF directory is outside the data.");

        var count = ReadUInt16(tiff, (int)offset, little);
        var end = offset + 2L + count * 12L;
        if (end + 4 > tiff.Length)
            throw new InvalidDataException("An EXIF directory runs past the data.");

        var entries = new List<Entry>(count);
        for (var i = 0; i < count; i++)
        {
            var position = (int)offset + 2 + i * 12;
            entries.Add(new Entry(
                ReadUInt16(tiff, position, little),
                ReadUInt16(tiff, position + 2, little),
                ReadUInt32(tiff, position + 4, little),
                tiff.Slice(position + 8, 4).ToArray()));
        }

        return (entries, ReadUInt32(tiff, (int)end, little));
    }

    private static ExifValue ValueOf(ReadOnlySpan<byte> tiff, bool little, Entry entry)
    {
        var size = (long)ExifValue.ItemSize(entry.Type) * entry.Count;
        ReadOnlySpan<byte> data;
        if (size <= 4)
        {
            data = entry.Field.AsSpan(0, (int)size);
        }
        else
        {
            var at = ReadUInt32(entry.Field, 0, little);
            if (at + size > tiff.Length)
                throw new InvalidDataException("An EXIF value is outside the data.");
            data = tiff.Slice((int)at, (int)size);
        }

        return new ExifValue(entry.Type, entry.Count, InFileOrder(data.ToArray(), entry.Type, little));
    }

    // Swapping is its own inverse, so this turns file order into big-endian order too.
    private static byte[] InFileOrder(byte[] data, ushort type, bool little)
    {
        var unit = ExifValue.UnitSize(type);
        var copy = data.ToArray();
        if (!little || unit == 1)
            return copy;

        for (var at = 0; at + unit <= copy.Length; at += unit)
            Array.Reverse(copy, at, unit);
        return copy;
    }

    private static void Align(List<byte> tiff)
    {
        if (tiff.Count % 2 != 0)
            tiff.Add(0);
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int at, bool little)
        => little ? BinaryPrimitives.ReadUInt16LittleEndian(data[at..]) : BinaryPrimitives.ReadUInt16BigEndian(data[at..]);

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int at, bool little)
        => little ? BinaryPrimitives.ReadUInt32LittleEndian(data[at..]) : BinaryPrimitives.ReadUInt32BigEndian(data[at..]);

    private static void WriteUInt16(byte[] data, int at, ushort value, bool little)
    {
        if (little)
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at), value);
        else
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(at), value);
    }

    private static void WriteUInt32(byte[] data, int at, uint value, bool little)
    {
        if (little)
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), value);
        else
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(at), value);
    }
}
