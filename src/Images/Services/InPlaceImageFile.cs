using System.Buffers.Binary;
using System.IO;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

/// <summary>What a file holds besides one flat picture. It decides how the file can be edited in place.</summary>
public enum FrameLayout
{
    /// <summary>One flat picture.</summary>
    Single,

    /// <summary>A GIF or WebP animation. Every frame can be edited and written back.</summary>
    Animation,

    /// <summary>A TIFF with several pages. Whole pages can be turned and written back.</summary>
    Pages,

    /// <summary>Frames or layers that a rewrite would lose, or that couldn't be counted.</summary>
    Other
}

/// <summary>
/// An edit that would lose part of the file. The message is written for the person using the app.
/// </summary>
public sealed class InPlaceEditRefusedException(string message) : InvalidOperationException(message);

/// <summary>
/// The rules for writing an edit back into the file it came from: which files can take it, and how
/// to write every frame or page without changing the ones the edit didn't touch.
/// </summary>
internal static class InPlaceImageFile
{
    private const uint LossyQuality = 92;
    private const uint LosslessQuality = 100;
    private const int HeaderLength = 64;
    private const int MaxPngChunksBeforePixels = 4096;
    private const ushort PhotoshopLayersTag = 37724;

    /// <summary>Reads just enough of the file to tell what it holds. Never throws for a bad file.</summary>
    public static FrameLayout Inspect(string path)
    {
        try
        {
            var buffer = new byte[HeaderLength];
            using var stream = MagickSafeReader.OpenSharedRead(path);
            ReadOnlySpan<byte> header = buffer.AsSpan(0, stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false));

            // A document that carries a picture's file name must not reach the document renderer.
            if (BackgroundDecodePolicy.GetDocumentType(header) is not null)
                return FrameLayout.Other;
            if (header.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
                return FrameLayout.Single;
            if (header.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47]))
                return HasAnimationChunk(stream) ? FrameLayout.Other : FrameLayout.Single;
            if (header.Length >= 12 && header[4..8].SequenceEqual("ftyp"u8))
                return IsHeifSequence(header) ? FrameLayout.Other : FrameLayout.Single;

            var isWebP = header.Length >= 16 && header.StartsWith("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8);
            var isTiff = header.StartsWith("II"u8) || header.StartsWith("MM"u8);
            if (isWebP && !header[12..16].SequenceEqual("VP8X"u8))
                return FrameLayout.Single;
            if (isTiff && HasPhotoshopLayers(stream, header))
                return FrameLayout.Other;

            var isGif = header.StartsWith("GIF8"u8);
            if (MagickSafeReader.CountFrames(path) <= 1)
                return FrameLayout.Single;
            return isGif || isWebP ? FrameLayout.Animation : isTiff ? FrameLayout.Pages : FrameLayout.Other;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MagickException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            // An unknown count must never be treated as "one frame": the rest would be lost.
            return FrameLayout.Other;
        }
    }

    /// <summary>
    /// Why an edit that can be repeated on every frame (rotate, remove metadata) can't be written
    /// into this file, or null when it can.
    /// </summary>
    public static string? GetBlockReason(string path, FrameLayout layout)
        => !ImageExportService.CanOverwrite(path) ? Strings.InPlaceEditFormat
            : layout == FrameLayout.Other ? Strings.InPlaceEditFrames
            : null;

    /// <summary>Why this file can't be cropped in place, or null when it can.</summary>
    public static string? GetCropBlockReason(string path, FrameLayout layout)
        => !ImageExportService.CanOverwrite(path) ? Strings.MainCropUnavailable
            : layout == FrameLayout.Pages ? Strings.InPlaceEditPages
            : GetBlockReason(path, layout);

    /// <summary>Reads every frame of an animation or a multi-page file, and the main picture of anything else.</summary>
    public static MagickImageCollection ReadFrames(string path, FrameLayout layout)
    {
        MagickImageCollection frames = layout is FrameLayout.Animation or FrameLayout.Pages
            ? MagickSafeReader.ReadCollection(path)
            : [MagickSafeReader.Read(path)];
        AnimationMetadata.Restore(path, frames);
        return frames;
    }

    /// <summary>Keeps the file's own compression, or the closest one that doesn't lose detail.</summary>
    public static void KeepCompression(IList<IMagickImage<float>> frames)
    {
        foreach (var frame in frames)
        {
            switch (frame.Format)
            {
                // The decoder reports 100 for lossless WebP and nothing for lossy.
                case MagickFormat.WebP:
                    frame.Quality = frame.Quality >= LosslessQuality ? LosslessQuality : LossyQuality;
                    break;
                // Without a value the encoder falls back to a low default.
                case not MagickFormat.Png when frame.Quality == 0:
                    frame.Quality = LossyQuality;
                    break;
            }
        }

        if (frames.All(frame => frame.Format == MagickFormat.Tiff))
            KeepTiffCompression(frames);
    }

    /// <summary>
    /// The TIFF writer stores pages uncompressed unless told otherwise, and it takes one
    /// compression for the whole file. Pages that differ, and JPEG pages (which would lose detail
    /// again), are written with lossless ZIP.
    /// </summary>
    private static void KeepTiffCompression(IList<IMagickImage<float>> frames)
    {
        CompressionMethod? shared = null;
        foreach (var frame in frames)
        {
            var compression = frame.Compression is
                CompressionMethod.NoCompression or CompressionMethod.LZW or CompressionMethod.RLE or
                CompressionMethod.Fax or CompressionMethod.Group4 or CompressionMethod.LZMA or CompressionMethod.Zstd
                ? frame.Compression
                : CompressionMethod.Zip;

            // A 1-bit or 16-color scan that gained colors in an edit needs room for them.
            if (frame.Depth < 8 && frame.TotalColors > 1u << (int)frame.Depth)
            {
                frame.Settings.ColorType = frame.HasAlpha ? ColorType.TrueColorAlpha : ColorType.TrueColor;
                frame.Depth = 8;
                if (compression is CompressionMethod.Fax or CompressionMethod.Group4)
                    compression = CompressionMethod.Zip;
            }

            shared = shared is null || shared == compression ? compression : CompressionMethod.Zip;
        }

        foreach (var frame in frames)
            frame.Settings.Compression = shared ?? CompressionMethod.Zip;
    }

    /// <summary>
    /// Writes the frames in the format they were read from. A stream is used because the codec
    /// treats a percent sign in a file or folder name as a page-number pattern.
    /// </summary>
    public static void Write(MagickImageCollection frames, Stream stream)
    {
        frames.Write(stream, frames[0].Format);
        AnimationMetadata.Append(frames[0], stream);
    }

    private static bool HasAnimationChunk(Stream stream)
    {
        Span<byte> chunk = stackalloc byte[8];
        stream.Position = 8;
        for (var i = 0; i < MaxPngChunksBeforePixels; i++)
        {
            if (stream.ReadAtLeast(chunk, chunk.Length, throwOnEndOfStream: false) < chunk.Length)
                return false;
            var type = chunk[4..];
            if (type.SequenceEqual("acTL"u8))
                return true;
            if (type.SequenceEqual("IDAT"u8) || type.SequenceEqual("IEND"u8))
                return false;
            stream.Position += BinaryPrimitives.ReadUInt32BigEndian(chunk) + 4L;
        }

        return true;
    }

    // Image sequences name "msf1", "hevs" or "hevc" as their main brand, or list "avis".
    private static bool IsHeifSequence(ReadOnlySpan<byte> header)
    {
        var brand = header[8..12];
        if (brand.SequenceEqual("msf1"u8) || brand.SequenceEqual("hevs"u8) || brand.SequenceEqual("hevc"u8))
            return true;

        var end = (int)Math.Min((uint)header.Length, BinaryPrimitives.ReadUInt32BigEndian(header));
        for (var offset = 8; offset + 4 <= end; offset += 4)
        {
            if (header.Slice(offset, 4).SequenceEqual("avis"u8))
                return true;
        }

        return false;
    }

    // Photoshop keeps a TIFF's layers in one private tag that the codec doesn't write back.
    private static bool HasPhotoshopLayers(Stream stream, ReadOnlySpan<byte> header)
    {
        if (header.Length < 8)
            return false;

        var little = header[0] == (byte)'I';
        if (ReadUInt16(header[2..], little) != 42)
            return false;

        Span<byte> entry = stackalloc byte[12];
        stream.Position = ReadUInt32(header[4..], little);
        if (stream.ReadAtLeast(entry[..2], 2, throwOnEndOfStream: false) < 2)
            return false;

        for (var remaining = ReadUInt16(entry, little); remaining > 0; remaining--)
        {
            if (stream.ReadAtLeast(entry, entry.Length, throwOnEndOfStream: false) < entry.Length)
                return false;
            if (ReadUInt16(entry, little) == PhotoshopLayersTag)
                return true;
        }

        return false;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> bytes, bool little)
        => little ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) : BinaryPrimitives.ReadUInt16BigEndian(bytes);

    private static uint ReadUInt32(ReadOnlySpan<byte> bytes, bool little)
        => little ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt32BigEndian(bytes);
}
