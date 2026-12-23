using System.IO;

namespace Images.Services;

/// <summary>
/// Decides which files the app may decode on its own, for example for a folder thumbnail or a
/// preload. Documents wait until someone opens them, so a PDF that only sits in Downloads never
/// reaches Ghostscript. ImageMagick picks its decoder from the first bytes of a file and ignores
/// the name, so this reads them too.
/// </summary>
internal static class BackgroundDecodePolicy
{
    private const int HeaderLength = 5;

    /// <summary>
    /// Returns a short type name such as "PDF" for a document or archive that has to wait for an
    /// explicit open, or null when the file may be decoded in the background.
    /// </summary>
    public static string? GetHeldType(string path)
    {
        if (SupportedImageFormats.RequiresGhostscript(path) || SupportedImageFormats.IsArchive(path))
            return Path.GetExtension(path).TrimStart('.').ToUpperInvariant();

        Span<byte> header = stackalloc byte[HeaderLength];
        using var stream = MagickSafeReader.OpenSharedRead(path);
        return GetDocumentType(header[..stream.ReadAtLeast(header, HeaderLength, throwOnEndOfStream: false)]);
    }

    /// <summary>
    /// Returns the type name when the content is a document that Ghostscript would render.
    /// </summary>
    public static string? GetDocumentType(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith("%PDF"u8)) return "PDF";
        if (header.StartsWith("%!"u8) || header.StartsWith("\u0004%!"u8)) return "PS";
        if (header.StartsWith((ReadOnlySpan<byte>)[0xC5, 0xD0, 0xD3, 0xC6])) return "EPS"; // EPS with a preview image
        if (header.StartsWith((ReadOnlySpan<byte>)[0xFF, 0x57, 0x50, 0x43])) return "WPG"; // can carry PostScript
        return null;
    }
}
