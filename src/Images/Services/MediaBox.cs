using System.Buffers.Binary;
using System.IO;
using System.Text;
using Images.Localization;

namespace Images.Services;

/// <summary>
/// One block of a file built from nested boxes, such as JPEG 2000 and Canon's CR3. The content runs
/// from <paramref name="Start"/> up to <paramref name="End"/>.
/// </summary>
internal readonly record struct MediaBox(string Type, long HeaderStart, long Start, long End)
{
    private const int MaxContentBytes = 64 * 1024 * 1024;

    /// <summary>Stops at the first box that doesn't fit in the area it's in.</summary>
    public static IEnumerable<MediaBox> Read(Stream stream, long start, long end)
    {
        var header = new byte[16];
        while (start + 8 <= end)
        {
            stream.Position = start;
            stream.ReadExactly(header, 0, 8);
            long length = BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = Encoding.Latin1.GetString(header, 4, 4);
            var contentStart = start + 8;

            // 1 means a long length follows, 0 means the box runs to the end.
            if (length == 1 && start + 16 <= end)
            {
                stream.ReadExactly(header, 8, 8);
                length = BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(8));
                contentStart += 8;
            }
            else if (length == 0)
            {
                length = end - start;
            }

            if (length < contentStart - start || length > end - start)
                yield break;

            yield return new MediaBox(type, start, contentStart, start + length);
            start += length;
        }
    }

    public byte[] ReadContent(Stream stream)
    {
        if (End - Start > MaxContentBytes)
            throw new InvalidOperationException(Strings.MediaBoxMetadataTooLarge);

        var content = new byte[End - Start];
        stream.Position = Start;
        stream.ReadExactly(content);
        return content;
    }
}
