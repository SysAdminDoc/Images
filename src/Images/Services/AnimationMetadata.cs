using System.Buffers.Binary;
using System.IO;
using ImageMagick;

namespace Images.Services;

/// <summary>
/// Carries the metadata that the codec loses in GIF and animated WebP files. It doesn't read the
/// color profile, EXIF or XMP of an animated WebP at all, and it garbles the XMP of a GIF, so an
/// edit would drop them and "remove location" would call a file clean that isn't.
/// </summary>
internal static class AnimationMetadata
{
    private const string GarbledGifXmp = "gif:XMP DataXMP";

    private static readonly byte[] GifXmpStart = [0x21, 0xFF, 0x0B, .. "XMP DataXMP"u8];

    // GIF readers that don't know XMP see its text as data blocks of odd lengths. This run of
    // falling lengths leads them to the closing zero from wherever they land in it.
    private static readonly byte[] GifXmpEnd =
        [0x01, .. Enumerable.Range(0, 256).Select(i => (byte)(255 - i)), 0x00];

    /// <summary>Puts the file's own metadata on its first frame.</summary>
    public static void Restore(string path, IList<IMagickImage<float>> frames)
    {
        if (frames[0].Format == MagickFormat.WebP)
            RestoreWebP(path, frames[0]);
        else if (frames[0].Format is MagickFormat.Gif or MagickFormat.Gif87)
            RestoreGifXmp(path, frames);
    }

    /// <summary>Adds the XMP of the first frame to a finished GIF. Other formats already have theirs.</summary>
    public static void Append(IMagickImage<float> firstFrame, Stream written)
    {
        if (firstFrame.Format is not (MagickFormat.Gif or MagickFormat.Gif87) ||
            firstFrame.GetProfile("xmp") is not { } xmp)
        {
            return;
        }

        // The last byte closes the file, so the block goes in front of it.
        written.Position = written.Length - 1;
        written.Write([.. GifXmpStart, .. xmp.ToByteArray(), .. GifXmpEnd, 0x3B]);
    }

    private static void RestoreWebP(string path, IMagickImage<float> frame)
    {
        using var stream = MagickSafeReader.OpenSharedRead(path);
        Span<byte> chunk = stackalloc byte[8];
        stream.Position = 12;
        while (stream.ReadAtLeast(chunk, chunk.Length, throwOnEndOfStream: false) == chunk.Length)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            var next = stream.Position + size + (size & 1);
            if (stream.Position + size > stream.Length)
                return;

            var type = chunk[..4];
            var name = type.SequenceEqual("ICCP"u8) ? "icc"
                : type.SequenceEqual("EXIF"u8) ? "exif"
                : type.SequenceEqual("XMP "u8) ? "xmp"
                : null;
            if (name is not null && size > 0 && !frame.HasProfile(name))
            {
                var data = new byte[size];
                stream.ReadExactly(data);
                frame.SetProfile(new ImageProfile(name, data));
            }

            stream.Position = next;
        }
    }

    private static void RestoreGifXmp(string path, IList<IMagickImage<float>> frames)
    {
        byte[]? xmp = null;
        foreach (var frame in frames)
        {
            // Right only for the rare file that stores its XMP in ordinary data blocks.
            xmp ??= frame.GetProfile(GarbledGifXmp)?.ToByteArray();
            frame.RemoveProfile(GarbledGifXmp);
        }

        using var stream = MagickSafeReader.OpenSharedRead(path);
        var file = new byte[stream.Length];
        stream.ReadExactly(file);
        var start = file.AsSpan().IndexOf(GifXmpStart);
        if (start >= 0)
        {
            var data = file.AsSpan(start + GifXmpStart.Length);
            var end = data.IndexOf(GifXmpEnd);
            if (end >= 0)
                xmp = data[..end].ToArray();
        }

        if (xmp is { Length: > 0 })
            frames[0].SetProfile(new ImageProfile("xmp", xmp));
    }
}
