using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Images.Services;

/// <summary>
/// The IPTC-IIM block a JPEG keeps in its Photoshop resources (resource 1028): records of
/// <c>0x1C</c>, record number, dataset number, length and data. Only the datasets of the fields
/// being changed are replaced; the rest stay byte for byte.
/// </summary>
internal static class IptcRecords
{
    private const byte Marker = 0x1C;
    private const byte EnvelopeRecord = 1;
    private const byte ApplicationRecord = 2;
    private const byte CodedCharacterSet = 90;
    private const byte RecordVersion = 0;
    private const byte DateCreated = 55;
    private const byte TimeCreated = 60;

    // ESC % G: the text is UTF-8.
    private static readonly byte[] Utf8Marker = [0x1B, 0x25, 0x47];

    internal sealed record DataSet(byte Record, byte Number, byte[] Data);

    /// <summary>Returns what could be read; the rest of a damaged block is dropped.</summary>
    internal static List<DataSet> Parse(ReadOnlySpan<byte> data)
    {
        var sets = new List<DataSet>();
        var position = 0;
        while (position + 5 <= data.Length && data[position] == Marker)
        {
            var record = data[position + 1];
            var number = data[position + 2];
            int length = BinaryPrimitives.ReadUInt16BigEndian(data[(position + 3)..]);
            position += 5;

            // Longer data says how many bytes hold its length.
            if ((length & 0x8000) != 0)
            {
                var size = length & 0x7FFF;
                if (size is 0 or > 4 || position + size > data.Length)
                    break;

                length = 0;
                for (var i = 0; i < size; i++)
                    length = (length << 8) | data[position + i];
                position += size;
            }

            if (length < 0 || position + length > data.Length)
                break;

            sets.Add(new DataSet(record, number, data.Slice(position, length).ToArray()));
            position += length;
        }

        return sets;
    }

    internal static byte[] Serialize(IEnumerable<DataSet> sets)
    {
        using var buffer = new MemoryStream();
        foreach (var set in sets)
        {
            buffer.Write([Marker, set.Record, set.Number]);
            if (set.Data.Length <= 0x7FFF)
            {
                buffer.Write([(byte)(set.Data.Length >> 8), (byte)set.Data.Length]);
            }
            else
            {
                buffer.Write([0x80, 4]);
                buffer.Write([(byte)(set.Data.Length >> 24), (byte)(set.Data.Length >> 16), (byte)(set.Data.Length >> 8), (byte)set.Data.Length]);
            }

            buffer.Write(set.Data);
        }

        return buffer.ToArray();
    }

    internal static Dictionary<MetadataField, string> Read(ReadOnlySpan<byte> data)
    {
        var sets = Parse(data);
        var encoding = IsUtf8(sets) ? Encoding.UTF8 : Encoding.Latin1;
        var values = new Dictionary<MetadataField, string>();
        foreach (var info in MetadataFields.All.Where(info => info.IptcDataSet != 0))
        {
            List<string> Items(byte number) => sets
                .Where(set => set.Record == ApplicationRecord && set.Number == number)
                .Select(set => encoding.GetString(set.Data).TrimEnd('\0').Trim())
                .Where(text => text.Length > 0)
                .ToList();

            var items = Items(info.IptcDataSet);
            var value = info.Kind switch
            {
                XmpValueKind.Date => CaptureDateText.TryFromIptc(items.FirstOrDefault(), Items(TimeCreated).FirstOrDefault(), out var date) ? date.ToXmp() : "",
                _ when info.IsList => MetadataFields.Normalize(info.Field, MetadataFields.JoinList(info, items)),
                _ => MetadataFields.Normalize(info.Field, items.FirstOrDefault())
            };
            if (value.Length > 0)
                values[info.Field] = value;
        }

        return values;
    }

    /// <summary>
    /// Returns the block with the changed fields, the same array when IPTC has none of them, or
    /// null when there was no block and none is needed.
    /// </summary>
    internal static byte[]? Apply(byte[]? data, IReadOnlyDictionary<MetadataField, string> changes)
    {
        var touched = changes
            .Select(change => (Info: MetadataFields.Info(change.Key), Value: MetadataFields.Normalize(change.Key, change.Value)))
            .Where(change => change.Info.IptcDataSet != 0)
            .ToList();
        if (touched.Count == 0)
            return data;

        var sets = data is null ? [] : Parse(data);
        var current = data is null ? [] : Read(data);
        touched.RemoveAll(change => current.GetValueOrDefault(change.Info.Field, "") == change.Value);
        if (touched.Count == 0 || (data is null && touched.All(change => change.Value.Length == 0)))
            return data;

        // Text written by programs that didn't say how is read as Latin-1, and kept readable when
        // the block becomes UTF-8.
        if (!DeclaresUtf8(sets))
        {
            var legacy = !IsUtf8(sets);
            sets = sets
                .Select(set => legacy && IsText(set)
                    ? set with { Data = Encoding.UTF8.GetBytes(Encoding.Latin1.GetString(set.Data)) }
                    : set)
                .Where(set => !(set.Record == EnvelopeRecord && set.Number == CodedCharacterSet))
                .ToList();
            sets.Insert(sets.FindLastIndex(set => set.Record == EnvelopeRecord) + 1, new DataSet(EnvelopeRecord, CodedCharacterSet, Utf8Marker));
        }

        if (!sets.Any(set => set.Record == ApplicationRecord))
            sets.Add(new DataSet(ApplicationRecord, RecordVersion, [0, 4]));

        foreach (var (info, value) in touched)
        {
            byte[] numbers = info.Kind == XmpValueKind.Date ? [DateCreated, TimeCreated] : [info.IptcDataSet];
            var at = sets.FindIndex(set => set.Record == ApplicationRecord && numbers.Contains(set.Number));
            sets.RemoveAll(set => set.Record == ApplicationRecord && numbers.Contains(set.Number));
            if (at < 0 || at > sets.Count)
                at = sets.FindLastIndex(set => set.Record <= ApplicationRecord) + 1;

            sets.InsertRange(at, Encode(info, value));
        }

        return Serialize(sets);
    }

    private static IEnumerable<DataSet> Encode(MetadataFieldInfo info, string value)
    {
        if (value.Length == 0)
            return [];

        if (info.Kind == XmpValueKind.Date)
        {
            if (!CaptureDateText.TryParse(value, out var date))
                return [];

            var (day, time) = date.ToIptc();
            return [new DataSet(ApplicationRecord, DateCreated, Encoding.ASCII.GetBytes(day)), new DataSet(ApplicationRecord, TimeCreated, Encoding.ASCII.GetBytes(time))];
        }

        var items = info.IsList ? MetadataFields.SplitList(info, value) : [value];
        return items.Select(item => new DataSet(ApplicationRecord, info.IptcDataSet, Encoding.UTF8.GetBytes(item)));
    }

    private static bool DeclaresUtf8(List<DataSet> sets)
        => sets.Any(set => set.Record == EnvelopeRecord && set.Number == CodedCharacterSet && set.Data.AsSpan().SequenceEqual(Utf8Marker));

    private static bool IsUtf8(List<DataSet> sets)
        => DeclaresUtf8(sets) || sets.Where(IsText).All(set => set.Data.All(value => value < 0x80));

    // The text datasets of the application record; the version and the previews are binary.
    private static bool IsText(DataSet set) => set.Record == ApplicationRecord && set.Number is > RecordVersion and < 150;
}
