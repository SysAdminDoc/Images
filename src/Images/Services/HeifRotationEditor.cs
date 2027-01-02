using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Images.Services;

/// <summary>
/// V140-387: turns a HEIF picture (HEIC, AVIF) by rewriting the rotation property (<c>irot</c>) of its
/// primary item, so the coded picture stays byte for byte as it was. The primary's thumbnails and its
/// auxiliary images (alpha, depth, gain map) get the same turn, a rotation already there is composed
/// with the new one instead of stacked, and an EXIF orientation is reset to 1, since MIAF readers
/// take the turn from the boxes alone. A layout it can't edit safely returns null with the reason,
/// and the caller re-encodes instead.
/// </summary>
/// <remarks>
/// Only quarter turns are edited here. A flip needs an <c>imir</c> property, and readers and the two
/// HEIF editions don't agree on which way its axis 0 mirrors, so flips keep the re-encode.
/// </remarks>
internal static class HeifRotationEditor
{
    internal sealed record Edit(byte[] File, int ItemsTurned, bool ExifReset);

    private readonly record struct Box(string Type, int Start, int Body, int End);

    private readonly record struct Association(bool Essential, int Index);

    private sealed class ItemProperties(uint itemId, List<Association> associations)
    {
        public uint ItemId { get; } = itemId;
        public List<Association> Associations { get; } = associations;
    }

    private sealed class Unsupported(string reason) : Exception(reason);

    /// <param name="clockwiseQuarterTurns">1, 2 or 3: how far the picture turns clockwise as it's seen.</param>
    public static Edit? TryRotate(byte[] file, int clockwiseQuarterTurns, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(file);
        reason = null;
        var turn = ((clockwiseQuarterTurns % 4) + 4) % 4;
        if (turn == 0)
        {
            reason = "no turn";
            return null;
        }

        try
        {
            return Rotate(file, turn);
        }
        catch (Unsupported ex)
        {
            reason = ex.Message;
            return null;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException)
        {
            reason = "damaged HEIF boxes";
            return null;
        }
    }

    private static Edit Rotate(byte[] file, int clockwiseTurns)
    {
        var top = ReadBoxes(file, 0, file.Length) ?? throw new Unsupported("damaged top-level boxes");
        if (top.Count == 0 || top[0].Type != "ftyp")
            throw new Unsupported("not an ISO media file");
        if (top.Any(box => box.Type is "moov" or "moof"))
            throw new Unsupported("image sequence");
        var metas = top.Where(box => box.Type == "meta").ToList();
        if (metas.Count != 1)
            throw new Unsupported("no single meta box");
        var meta = metas[0];

        var children = ReadBoxes(file, meta.Body + 4, meta.End) ?? throw new Unsupported("damaged meta box");
        var primary = ReadPrimaryItem(file, One(children, "pitm"));
        var itemTypes = ReadItemTypes(file, One(children, "iinf"));
        if (itemTypes.ContainsValue("tmap"))
            throw new Unsupported("tone-map gain map item");
        var references = children.Where(box => box.Type == "iref").SelectMany(box => ReadReferences(file, box)).ToList();

        var iprp = One(children, "iprp");
        var iprpChildren = ReadBoxes(file, iprp.Body, iprp.End) ?? throw new Unsupported("damaged iprp box");
        var ipco = One(iprpChildren, "ipco");
        var ipma = One(iprpChildren, "ipma");
        var properties = ReadBoxes(file, ipco.Body, ipco.End) ?? throw new Unsupported("damaged ipco box");
        var (ipmaVersion, ipmaFlags, entries) = ReadAssociations(file, ipma);

        // The primary, its thumbnails and auxiliary images, and theirs in turn.
        var turned = new HashSet<uint> { primary };
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var (type, from, to) in references)
            {
                if (type is "thmb" or "auxl" && to.Any(turned.Contains) && turned.Add(from))
                    grew = true;
            }
        }

        // irot counts quarter turns counterclockwise.
        var counterClockwise = (4 - clockwiseTurns) % 4;
        var newBoxes = new List<byte[]>();
        var irotIndexByAngle = new Dictionary<int, int>();
        for (var i = 0; i < properties.Count; i++)
        {
            if (properties[i].Type == "irot" && properties[i].End - properties[i].Body >= 1)
                irotIndexByAngle.TryAdd(file[properties[i].Body] & 3, i + 1);
        }

        int IrotIndex(int angle)
        {
            if (irotIndexByAngle.TryGetValue(angle, out var index))
                return index;
            newBoxes.Add([0, 0, 0, 9, (byte)'i', (byte)'r', (byte)'o', (byte)'t', (byte)angle]);
            index = properties.Count + newBoxes.Count;
            irotIndexByAngle[angle] = index;
            return index;
        }

        string TypeOf(Association association)
            => association.Index >= 1 && association.Index <= properties.Count ? properties[association.Index - 1].Type : "";

        foreach (var itemId in turned)
        {
            if (!itemTypes.ContainsKey(itemId))
                throw new Unsupported("a referenced item isn't listed");
            if (!entries.TryGetValue(itemId, out var item))
                entries[itemId] = item = new ItemProperties(itemId, []);

            var list = item.Associations;
            var irotAt = list.FindIndex(a => TypeOf(a) == "irot");
            var imirAt = list.FindIndex(a => TypeOf(a) == "imir");
            if (list.Count(a => TypeOf(a) == "irot") > 1 || list.Count(a => TypeOf(a) == "imir") > 1)
                throw new Unsupported("repeated transform properties");
            if (irotAt >= 0 && imirAt >= 0 && imirAt < irotAt)
                throw new Unsupported("mirror before rotation");

            var angle = irotAt >= 0 ? file[properties[list[irotAt].Index - 1].Body] & 3 : 0;
            // A mirror after the rotation turns the other way round: M * R(a) seen turned by R(b) is M * R(a - b).
            var composed = imirAt >= 0 ? (angle - counterClockwise + 4) % 4 : (angle + counterClockwise) % 4;

            if (irotAt >= 0)
                list.RemoveAt(irotAt);
            if (composed == 0)
                continue;
            var insertAt = irotAt >= 0 ? irotAt : imirAt >= 0 ? imirAt : list.Count;
            list.Insert(insertAt, new Association(Essential: true, IrotIndex(composed)));
        }

        var propertyCount = properties.Count + newBoxes.Count;
        if (propertyCount > 0x7FFF)
            throw new Unsupported("too many properties");
        if (propertyCount > 0x7F)
            ipmaFlags |= 1;

        var newIpco = WrapBox("ipco", Concat([file.AsSpan(ipco.Body, ipco.End - ipco.Body).ToArray(), .. newBoxes]));
        var newIpma = WriteAssociations(ipmaVersion, ipmaFlags, entries.Values);
        var newIprp = WrapBox("iprp", Concat(iprpChildren.Select(child => child.Type switch
        {
            "ipco" => newIpco,
            "ipma" => newIpma,
            _ => Slice(file, child)
        })));

        var iloc = One(children, "iloc");
        var metaPayload = new List<byte[]> { file.AsSpan(meta.Body, 4).ToArray() };
        byte[]? newIloc = null;
        foreach (var child in children)
        {
            if (child.Type == "iprp")
                metaPayload.Add(newIprp);
            else if (child.Type == "iloc")
                metaPayload.Add(newIloc = Slice(file, child));
            else
                metaPayload.Add(Slice(file, child));
        }

        // The iloc copy is patched in place, so the offsets move before the meta box is put together.
        var delta = 8L + metaPayload.Sum(part => (long)part.Length) - (meta.End - meta.Start);
        var exifAt = ShiftLocations(file, iloc, newIloc!, meta, delta, itemTypes, references, turned);
        var newMeta = WrapBox("meta", Concat(metaPayload));

        var output = Concat([file.AsSpan(0, meta.Start).ToArray(), newMeta, file.AsSpan(meta.End).ToArray()]);
        var exifReset = false;
        foreach (var (start, length) in exifAt)
            exifReset |= ResetExifOrientation(output, start, length);
        return new Edit(output, turned.Count, exifReset);
    }

    /// <summary>Each item's rotation properties in association order, as counterclockwise quarter turns.</summary>
    internal static Dictionary<uint, int[]> ReadRotations(byte[] file)
    {
        var top = ReadBoxes(file, 0, file.Length) ?? throw new InvalidDataException("damaged top-level boxes");
        var meta = One(top, "meta");
        var children = ReadBoxes(file, meta.Body + 4, meta.End) ?? throw new InvalidDataException("damaged meta box");
        var iprp = One(children, "iprp");
        var iprpChildren = ReadBoxes(file, iprp.Body, iprp.End) ?? throw new InvalidDataException("damaged iprp box");
        var ipco = One(iprpChildren, "ipco");
        var properties = ReadBoxes(file, ipco.Body, ipco.End) ?? throw new InvalidDataException("damaged ipco box");
        var (_, _, entries) = ReadAssociations(file, One(iprpChildren, "ipma"));
        return entries.Values.ToDictionary(
            entry => entry.ItemId,
            entry => entry.Associations
                .Where(a => a.Index >= 1 && a.Index <= properties.Count && properties[a.Index - 1].Type == "irot")
                .Select(a => file[properties[a.Index - 1].Body] & 3)
                .ToArray());
    }

    private static Box One(List<Box> boxes, string type)
    {
        var found = boxes.Where(box => box.Type == type).ToList();
        return found.Count == 1 ? found[0] : throw new Unsupported($"no single {type} box");
    }

    private static List<Box>? ReadBoxes(byte[] data, int start, int end)
    {
        var boxes = new List<Box>();
        var pos = start;
        while (pos < end)
        {
            if (end - pos < 8)
                return null;
            long size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos));
            var type = Encoding.ASCII.GetString(data, pos + 4, 4);
            var header = 8;
            if (size == 1)
            {
                if (end - pos < 16)
                    return null;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(pos + 8));
                header = 16;
            }
            else if (size == 0)
            {
                size = end - pos;
            }

            if (type == "uuid")
                header += 16;
            if (size < header || size > end - pos)
                return null;
            boxes.Add(new Box(type, pos, pos + header, pos + (int)size));
            pos += (int)size;
        }

        return boxes;
    }

    private static uint ReadPrimaryItem(byte[] file, Box pitm)
        => file[pitm.Body] == 0
            ? BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(pitm.Body + 4))
            : BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pitm.Body + 4));

    private static Dictionary<uint, string> ReadItemTypes(byte[] file, Box iinf)
    {
        var countSize = file[iinf.Body] == 0 ? 2 : 4;
        var infes = ReadBoxes(file, iinf.Body + 4 + countSize, iinf.End) ?? throw new Unsupported("damaged iinf box");
        var types = new Dictionary<uint, string>();
        foreach (var infe in infes.Where(box => box.Type == "infe"))
        {
            var version = file[infe.Body];
            if (version < 2)
                throw new Unsupported("old item info");
            var pos = infe.Body + 4;
            uint id;
            if (version == 2)
            {
                id = BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(pos));
                pos += 2;
            }
            else
            {
                id = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos));
                pos += 4;
            }

            types[id] = Encoding.ASCII.GetString(file, pos + 2, 4);
        }

        return types;
    }

    private static List<(string Type, uint From, uint[] To)> ReadReferences(byte[] file, Box iref)
    {
        var wide = file[iref.Body] != 0;
        var idSize = wide ? 4 : 2;
        uint Id(int at) => wide ? BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(at)) : BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(at));

        var found = new List<(string Type, uint From, uint[] To)>();
        foreach (var reference in ReadBoxes(file, iref.Body + 4, iref.End) ?? throw new Unsupported("damaged iref box"))
        {
            var from = Id(reference.Body);
            var count = BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(reference.Body + idSize));
            var to = new uint[count];
            for (var i = 0; i < count; i++)
                to[i] = Id(reference.Body + idSize + 2 + i * idSize);
            found.Add((reference.Type, from, to));
        }

        return found;
    }

    private static (byte Version, int Flags, SortedDictionary<uint, ItemProperties> Entries) ReadAssociations(byte[] file, Box ipma)
    {
        var version = file[ipma.Body];
        var flags = (file[ipma.Body + 1] << 16) | (file[ipma.Body + 2] << 8) | file[ipma.Body + 3];
        var count = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(ipma.Body + 4));
        var pos = ipma.Body + 8;
        var entries = new SortedDictionary<uint, ItemProperties>();
        for (var i = 0u; i < count; i++)
        {
            uint id;
            if (version < 1)
            {
                id = BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(pos));
                pos += 2;
            }
            else
            {
                id = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos));
                pos += 4;
            }

            var associations = new List<Association>();
            var n = file[pos++];
            for (var j = 0; j < n; j++)
            {
                if ((flags & 1) != 0)
                {
                    var raw = BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(pos));
                    pos += 2;
                    associations.Add(new Association((raw & 0x8000) != 0, raw & 0x7FFF));
                }
                else
                {
                    var raw = file[pos++];
                    associations.Add(new Association((raw & 0x80) != 0, raw & 0x7F));
                }
            }

            if (!entries.TryAdd(id, new ItemProperties(id, associations)))
                throw new Unsupported("an item listed twice in ipma");
        }

        if (pos > ipma.End)
            throw new Unsupported("damaged ipma box");
        return (version, flags, entries);
    }

    private static byte[] WriteAssociations(byte version, int flags, IEnumerable<ItemProperties> entries)
    {
        using var body = new MemoryStream();
        body.WriteByte(version);
        body.WriteByte((byte)(flags >> 16));
        body.WriteByte((byte)(flags >> 8));
        body.WriteByte((byte)flags);
        var list = entries.ToList();
        WriteUInt32(body, (uint)list.Count);
        foreach (var entry in list)
        {
            if (version < 1)
            {
                if (entry.ItemId > ushort.MaxValue)
                    throw new Unsupported("item id too large for ipma");
                WriteUInt16(body, (ushort)entry.ItemId);
            }
            else
            {
                WriteUInt32(body, entry.ItemId);
            }

            if (entry.Associations.Count > byte.MaxValue)
                throw new Unsupported("too many associations");
            body.WriteByte((byte)entry.Associations.Count);
            foreach (var association in entry.Associations)
            {
                if ((flags & 1) != 0)
                    WriteUInt16(body, (ushort)((association.Essential ? 0x8000 : 0) | association.Index));
                else
                    body.WriteByte((byte)((association.Essential ? 0x80 : 0) | association.Index));
            }
        }

        return WrapBox("ipma", body.ToArray());
    }

    /// <summary>
    /// Moves every file offset in <c>iloc</c> that points past the meta box by <paramref name="delta"/>,
    /// writing into <paramref name="newIloc"/> (a copy of the box). Returns where each EXIF block for a
    /// turned item lands in the new file.
    /// </summary>
    private static List<(long Start, long Length)> ShiftLocations(
        byte[] file, Box iloc, byte[] newIloc, Box meta, long delta,
        Dictionary<uint, string> itemTypes, List<(string Type, uint From, uint[] To)> references, HashSet<uint> turned)
    {
        var body = iloc.Body - iloc.Start;
        var version = newIloc[body];
        if (version > 2)
            throw new Unsupported("unknown iloc version");
        var offsetSize = newIloc[body + 4] >> 4;
        var lengthSize = newIloc[body + 4] & 15;
        var baseSize = newIloc[body + 5] >> 4;
        var indexSize = version is 1 or 2 ? newIloc[body + 5] & 15 : 0;
        foreach (var size in new[] { offsetSize, lengthSize, baseSize, indexSize })
        {
            if (size is not (0 or 4 or 8))
                throw new Unsupported("unusual iloc field size");
        }

        var pos = body + 6;
        uint count;
        if (version < 2)
        {
            count = BinaryPrimitives.ReadUInt16BigEndian(newIloc.AsSpan(pos));
            pos += 2;
        }
        else
        {
            count = BinaryPrimitives.ReadUInt32BigEndian(newIloc.AsSpan(pos));
            pos += 4;
        }

        var exifItems = itemTypes.Where(pair => pair.Value == "Exif"
                && references.Any(r => r.Type == "cdsc" && r.From == pair.Key && r.To.Any(turned.Contains)))
            .Select(pair => pair.Key)
            .ToHashSet();
        var exif = new List<(long Start, long Length)>();

        for (var i = 0u; i < count; i++)
        {
            uint id;
            if (version < 2)
            {
                id = BinaryPrimitives.ReadUInt16BigEndian(newIloc.AsSpan(pos));
                pos += 2;
            }
            else
            {
                id = BinaryPrimitives.ReadUInt32BigEndian(newIloc.AsSpan(pos));
                pos += 4;
            }

            var method = 0;
            if (version is 1 or 2)
            {
                method = BinaryPrimitives.ReadUInt16BigEndian(newIloc.AsSpan(pos)) & 15;
                pos += 2;
            }

            var dataReference = BinaryPrimitives.ReadUInt16BigEndian(newIloc.AsSpan(pos));
            pos += 2;
            var baseAt = pos;
            var baseOffset = ReadSized(newIloc, pos, baseSize);
            pos += baseSize;
            var extentCount = BinaryPrimitives.ReadUInt16BigEndian(newIloc.AsSpan(pos));
            pos += 2;
            var inFile = method == 0 && dataReference == 0;
            var moveBase = inFile && baseSize > 0 && baseOffset >= meta.End;
            for (var e = 0; e < extentCount; e++)
            {
                pos += indexSize;
                var offsetAt = pos;
                var extentOffset = ReadSized(newIloc, pos, offsetSize);
                pos += offsetSize;
                var length = ReadSized(newIloc, pos, lengthSize);
                pos += lengthSize;
                if (!inFile)
                    continue;

                var absolute = baseOffset + extentOffset;
                if (length == 0 && delta != 0)
                    throw new Unsupported("an extent that runs to the end of the file");
                if (absolute < meta.End && absolute + length > meta.Start)
                    throw new Unsupported("item data inside the meta box");
                if (absolute >= meta.End && !moveBase && delta != 0)
                {
                    if (offsetSize == 0)
                        throw new Unsupported("an extent with no offset field");
                    WriteSized(newIloc, offsetAt, offsetSize, extentOffset + delta);
                }

                if (exifItems.Contains(id) && extentCount == 1)
                    exif.Add((absolute >= meta.End ? absolute + delta : absolute, length));
            }

            if (moveBase && delta != 0)
                WriteSized(newIloc, baseAt, baseSize, baseOffset + delta);
        }

        return exif;
    }

    private static long ReadSized(byte[] data, int at, int size) => size switch
    {
        0 => 0,
        4 => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at)),
        _ => checked((long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(at)))
    };

    private static void WriteSized(byte[] data, int at, int size, long value)
    {
        if (value < 0 || (size == 4 && value > uint.MaxValue))
            throw new Unsupported("an offset that no longer fits");
        if (size == 4)
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(at), (uint)value);
        else
            BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(at), (ulong)value);
    }

    /// <summary>Sets IFD0's orientation to 1 in an EXIF item (4-byte header offset, then TIFF).</summary>
    private static bool ResetExifOrientation(byte[] file, long start, long length)
    {
        if (start < 0 || length < 12 || start + length > file.Length)
            return false;
        var end = start + length;
        var tiff = start + 4 + BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan((int)start));
        if (tiff + 8 > end)
            return false;
        var little = file[(int)tiff] == (byte)'I';
        if (!little && file[(int)tiff] != (byte)'M')
            return false;

        ushort U16(long at) => little
            ? BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan((int)at))
            : BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan((int)at));
        uint U32(long at) => little
            ? BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan((int)at))
            : BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan((int)at));

        var ifd = tiff + U32(tiff + 4);
        if (ifd + 2 > end)
            return false;
        var entries = U16(ifd);
        for (var i = 0; i < entries; i++)
        {
            var entry = ifd + 2 + i * 12L;
            if (entry + 12 > end)
                return false;
            if (U16(entry) != 0x0112 || U16(entry + 2) != 3)
                continue;
            if (U16(entry + 8) == 1)
                return false;
            var value = file.AsSpan((int)(entry + 8), 2);
            if (little)
                BinaryPrimitives.WriteUInt16LittleEndian(value, 1);
            else
                BinaryPrimitives.WriteUInt16BigEndian(value, 1);
            return true;
        }

        return false;
    }

    private static byte[] Slice(byte[] file, Box box) => file.AsSpan(box.Start, box.End - box.Start).ToArray();

    private static byte[] WrapBox(string type, byte[] payload)
    {
        var size = 8L + payload.Length;
        if (size > uint.MaxValue)
            throw new Unsupported("box too large");
        var box = new byte[size];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)size);
        Encoding.ASCII.GetBytes(type, box.AsSpan(4));
        payload.CopyTo(box, 8);
        return box;
    }

    private static byte[] Concat(IEnumerable<byte[]> parts)
    {
        using var stream = new MemoryStream();
        foreach (var part in parts)
            stream.Write(part);
        return stream.ToArray();
    }

    private static void WriteUInt16(Stream stream, ushort value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }
}
