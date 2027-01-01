using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Images.Services;

/// <summary>
/// Compacts a private copy of a flat, self-contained MP4. Never treats sample bytes as boxes.
/// Unknown containers, fragments and extra media extents could hide metadata or offsets we can't fix.
/// </summary>
internal sealed class MotionPhotoVideo(byte[] bytes, int length)
{
    private readonly record struct Box(int Start, int End, string Type)
    {
        public int Body => Start + 8;
    }

    // Keys a phone or camera writes that say nothing about where. Any other key goes, since a vendor's
    // own key could hold a place under any name.
    private static readonly HashSet<string> SafeKeys = new(StringComparer.Ordinal)
    {
        "com.android.version", "com.android.capture.fps", "com.android.manufacturer", "com.android.model",
        "com.apple.quicktime.make", "com.apple.quicktime.model", "com.apple.quicktime.software",
        "com.apple.quicktime.creationdate", "com.apple.quicktime.title", "com.apple.quicktime.content.identifier",
        "com.apple.quicktime.live-photo.auto", "com.apple.quicktime.full-frame-rate-playback-intent",
    };

    private readonly List<(int Start, int Width, int Count)> _tables = [];
    private int _written;
    private int _boxes;
    private Box _media;
    private int _shift;

    internal static ReadOnlyMemory<byte> StripLocation(ReadOnlyMemory<byte> video)
    {
        if (video.IsEmpty)
            return default;

        try
        {
            var copy = video.ToArray();
            var size = new MotionPhotoVideo(copy, copy.Length).Rewrite();
            // A second walk must find nothing to remove and all offsets inside the new mdat.
            return new MotionPhotoVideo(copy, size).Rewrite() == size ? copy.AsMemory(0, size) : default;
        }
        catch (InvalidDataException)
        {
            return default;
        }
    }

    private int Rewrite()
    {
        var at = 0;
        var fileType = Next(ref at, length);
        if (fileType.Type != "ftyp" || at < 16 || at % 4 != 0)
            throw new InvalidDataException();
        Copy(0, at);
        var movie = false;
        while (at < length)
        {
            var box = Next(ref at, length);
            switch (box.Type)
            {
                case "mdat" when _media.End == 0 && box.End > box.Body:
                    _media = box;
                    _shift = box.Start - _written;
                    Copy(box.Start, box.End);
                    break;
                case "moov" when !movie:
                    movie = true;
                    WriteBox(box, 0);
                    break;
                case "meta" or "udta" or "free" or "skip" or "wide":
                    WriteBox(box, 0);
                    break;
                default:
                    throw new InvalidDataException();
            }
        }

        if (!movie || _media.End == 0)
            throw new InvalidDataException();

        foreach (var (start, width, count) in _tables)
        {
            for (var i = 0; i < count; i++)
            {
                var slot = bytes.AsSpan(start + i * width, width);
                var offset = width == 4 ? BinaryPrimitives.ReadUInt32BigEndian(slot) : BinaryPrimitives.ReadUInt64BigEndian(slot);
                if (offset < (ulong)_media.Body || offset >= (ulong)_media.End)
                    throw new InvalidDataException();
                if (width == 4)
                    BinaryPrimitives.WriteUInt32BigEndian(slot, (uint)offset - (uint)_shift);
                else
                    BinaryPrimitives.WriteUInt64BigEndian(slot, offset - (ulong)_shift);
            }
        }
        return _written;
    }

    // Both zero (extends to EOF) and one (largesize) are outside this layout.
    private Box Next(ref int at, int end)
    {
        if (++_boxes > 100_000 || end - at < 8)
            throw new InvalidDataException();
        var size = Read(at);
        if (size < 8 || size > end - at)
            throw new InvalidDataException();
        var start = at;
        at += size;
        return new Box(start, at, Encoding.Latin1.GetString(bytes, start + 4, 4));
    }

    private void WriteBox(Box box, int depth)
    {
        if (depth > 16)
            throw new InvalidDataException();

        var start = _written;
        var at = box.Body;
        switch (box.Type)
        {
            case "©xyz" or "loci":
                return;
            case "moov" or "trak" or "mdia" or "minf" or "stbl" or "edts" or "dinf" or "udta" or "meta":
                Copy(box.Start, at);
                int[]? keys = null;
                if (box.Type == "meta")
                {
                    // ISO meta is a FullBox. QuickTime can start immediately with its children.
                    if (box.End - at >= 4 && Read(at) == 0)
                    {
                        Copy(at, at + 4);
                        at += 4;
                    }
                    for (var scan = at; scan < box.End;)
                    {
                        var child = Next(ref scan, box.End);
                        if (child.Type == "keys")
                            keys = keys is null ? ReadKeys(child) : throw new InvalidDataException();
                    }
                }

                while (at < box.End)
                {
                    var child = Next(ref at, box.End);
                    if (child.Type == "keys" && keys is not null)
                        WriteKeys(child, keys);
                    else if (child.Type == "ilst" && box.Type == "meta")
                        WriteItems(child, keys);
                    else
                        WriteBox(child, depth + 1);
                }
                Write(start, _written - start);
                return;
            case "stco" or "co64":
                var width = box.Type == "stco" ? 4 : 8;
                if (box.End - at < 8 || Read(at) != 0 || Read(at + 4) * (long)width != box.End - at - 8)
                    throw new InvalidDataException();
                _tables.Add((start + 16, width, Read(at + 4)));
                break;
            // Leaf boxes in a conventional phone recording. Reject unrecognized private data.
            case "free" or "skip" or "wide" or "mvhd" or "tkhd" or "mdhd" or "hdlr" or "elst" or
                 "vmhd" or "smhd" or "nmhd" or "dref" or "stsd" or "stts" or "ctts" or "stss" or
                 "stsc" or "stsz" or "stz2" or "sdtp" or "sgpd" or "sbgp" or "cslg" or "btrt" or
                 "©nam" or "©too" or "©day" or "©mak" or "©mod" or "©swr" or "©ART" or "©cmt" or "cprt":
                break;
            default:
                throw new InvalidDataException();
        }
        Copy(box.Start, box.End);
    }

    // ilst identifies each mdta key by its one-based position, even when it precedes keys.
    private int[] ReadKeys(Box box)
    {
        var at = box.Body;
        if (box.End - at < 8 || Read(at) != 0 || Read(at + 4) is < 0 or > 65535)
            throw new InvalidDataException();
        var keys = new int[Read(at + 4) + 1];
        at += 8;
        var kept = 0;
        for (var i = 1; i < keys.Length; i++)
        {
            var key = Next(ref at, box.End);
            if (key.Type != "mdta" || key.End == key.Body || key.End - key.Body > 4096)
                throw new InvalidDataException();
            if (SafeKeys.Contains(Encoding.UTF8.GetString(bytes, key.Body, key.End - key.Body)))
                keys[i] = ++kept;
        }
        if (at != box.End)
            throw new InvalidDataException();
        return keys;
    }

    private void WriteKeys(Box box, int[] keys)
    {
        var start = _written;
        var at = box.Body + 8;
        Copy(box.Start, at);
        var count = 0;
        for (var i = 1; i < keys.Length; i++)
        {
            var key = Next(ref at, box.End);
            if (keys[i] == 0)
                continue;
            Copy(key.Start, key.End);
            count++;
        }
        Write(start, _written - start);
        Write(start + 12, count);
    }

    private void WriteItems(Box box, int[]? keys)
    {
        var start = _written;
        Copy(box.Start, box.Body);
        for (var at = box.Body; at < box.End;)
        {
            var item = Next(ref at, box.End);
            if (item.Type is "©xyz" or "loci")
                continue;
            var index = Read(item.Start + 4);
            if (keys is not null)
            {
                if (index <= 0 || index >= keys.Length)
                    throw new InvalidDataException();
                if (keys[index] == 0)
                    continue;
                index = keys[index];
            }
            else if (item.Type is not ("©nam" or "©too" or "©day" or "©ART" or "©alb" or "©cmt" or "covr" or "trkn" or "cprt"))
                throw new InvalidDataException();

            for (var value = item.Body; value < item.End;)
                if (Next(ref value, item.End).Type != "data")
                    throw new InvalidDataException();
            var output = _written;
            Copy(item.Start, item.End);
            Write(output + 4, index);
        }
        Write(start, _written - start);
    }

    private int Read(int at) => BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at));

    private void Write(int at, int value) => BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(at), value);

    private void Copy(int start, int end)
    {
        if (start != _written)
            bytes.AsSpan(start, end - start).CopyTo(bytes.AsSpan(_written));
        _written += end - start;
    }
}
