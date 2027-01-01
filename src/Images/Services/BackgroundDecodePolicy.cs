using System.IO;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

/// <summary>
/// Decides which files the app may decode on its own, for example for a folder thumbnail or a
/// preload. Documents wait until someone opens them, so a PDF that only sits in Downloads never
/// reaches Ghostscript. ImageMagick picks its decoder from the first bytes of a file and ignores
/// the name, so this reads them too.
/// </summary>
internal static class BackgroundDecodePolicy
{
    // Long enough for every signature ImageMagick checks here; PICT's sits at byte 522.
    private const int HeaderLength = 1024;

    // Decoders that a crafted file can send into an endless loop or an unbounded allocation in
    // ImageMagick 7.1.2-37, the build Magick.NET 15.1.2 ships. 7.1.2-38 fixes them, and the hold
    // comes off once a Magick.NET release carries it. Opening such a file on purpose still works.
    private static readonly HashSet<string> LoopProneFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "FITS", "FTS", "HDR", "VICAR", "PICT", "PCT", "SVG", "SVGZ", "MSVG", "MVG", "RSVG"
    };

    private static readonly Dictionary<string, string> LoopProneExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".fits"] = "FITS", [".fit"] = "FITS", [".fts"] = "FITS", [".hdr"] = "HDR",
        [".vicar"] = "VICAR", [".pict"] = "PICT", [".pct"] = "PICT", [".svg"] = "SVG", [".svgz"] = "SVG"
    };

    /// <summary>
    /// Returns a short type name such as "PDF" for a document, archive or loop-prone format that
    /// has to wait for an explicit open, or null when the file may be decoded in the background.
    /// </summary>
    public static string? GetHeldType(string path)
    {
        if (SupportedImageFormats.RequiresGhostscript(path) || SupportedImageFormats.IsArchive(path))
            return Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        if (LoopProneExtensions.TryGetValue(Path.GetExtension(path), out var extensionType))
            return extensionType;

        var header = new byte[HeaderLength];
        using var stream = MagickSafeReader.OpenSharedRead(path);
        var read = stream.ReadAtLeast(header, HeaderLength, throwOnEndOfStream: false);
        return GetDocumentType(header.AsSpan(0, read)) ?? GetLoopProneType(header.AsSpan(0, read));
    }

    /// <summary>
    /// Returns the format name when ImageMagick would pick one of the loop-prone decoders for this
    /// content, whatever the file is called.
    /// </summary>
    public static string? GetLoopProneType(ReadOnlySpan<byte> header)
    {
        if (header.IsEmpty) return null;
        var format = MagickFormatInfo.Create(header)?.Format.ToString();
        return format is not null && LoopProneFormats.Contains(format) ? format.ToUpperInvariant() : null;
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

/// <summary>
/// The decode host refused a background read (<see cref="DecodeHostRequest.Background"/>) of a file
/// <see cref="BackgroundDecodePolicy"/> holds. Its name crosses the pipe as the error's kind.
/// </summary>
internal sealed class BackgroundDecodeRefusedException(string heldType)
    : Exception(Strings.Format(nameof(Strings.BackgroundDecodeExplicitOpenOnlyFormat), heldType))
{
    public string HeldType { get; } = heldType;
}
