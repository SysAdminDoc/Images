using System.IO;
using Images.Localization;

namespace Images.Services;

/// <summary>
/// Central catalog of file extensions the viewer is willing to discover and attempt to decode.
/// WIC and Magick.NET cover most raster formats in-process. PostScript-family document formats
/// require Ghostscript to be configured before Magick.NET can render them.
/// </summary>
public static class SupportedImageFormats
{
    public static readonly string[] CommonExtensions =
    [
        ".jpg", ".jpeg", ".jpe", ".jfif", ".jif", ".png", ".apng", ".gif", ".webp",
        ".heic", ".heif", ".hif", ".avif", ".jxl", ".tif", ".tiff", ".bmp", ".dib",
        ".ico", ".cur", ".hdp", ".jxr", ".wdp", ".wbmp"
    ];

    public static readonly string[] DesignExtensions =
    [
        ".psd", ".psb", ".tga", ".targa", ".pcx", ".dds", ".qoi", ".exr", ".hdr",
        ".pic", ".dpx", ".cin", ".sgi", ".rgb", ".rgba", ".bw", ".jp2", ".j2k",
        ".j2c", ".jpc", ".jpf", ".jpx", ".jpm", ".jpt", ".jps", ".pgx", ".xcf",
        ".ora", ".kra", ".dcx", ".rle", ".otb", ".pcd", ".pcds", ".picon", ".pix", ".pwp",
        ".sfw", ".vicar", ".viff", ".vips", ".xv", ".six", ".sixel",
        ".farbfeld", ".ff"
    ];

    public static readonly string[] PortableAndScientificExtensions =
    [
        ".xpm", ".xbm", ".pbm", ".pgm", ".ppm", ".pnm", ".pam", ".pfm", ".miff",
        ".jng", ".dcm", ".dicom", ".fits", ".fit", ".fts", ".pict", ".pct",
        ".ras", ".sun", ".xwd", ".fax", ".g3", ".g4"
    ];

    public static readonly string[] VectorExtensions =
    [
        ".svg", ".svgz", ".emf", ".wmf", ".wpg"
    ];

    public static readonly string[] DocumentPreviewExtensions =
    [
        ".pdf", ".pdfa", ".epdf", ".ps", ".ps2", ".ps3", ".eps", ".epsf", ".epsi",
        ".epi", ".ept", ".ept2", ".ept3", ".ai"
    ];

    public static readonly string[] ArchiveExtensions =
    [
        ".zip", ".cbz", ".rar", ".cbr", ".7z", ".cb7"
    ];

    public static readonly string[] RawExtensions =
    [
        ".cr2", ".cr3", ".crw", ".nef", ".nrw", ".arw", ".srf", ".sr2",
        ".dng", ".raf", ".rw2", ".orf", ".pef", ".3fr", ".erf", ".mef",
        ".mrw", ".x3f", ".rwl", ".iiq", ".kdc", ".k25", ".dcr", ".srw", ".mos",
        ".fff", ".gpr", ".bay", ".cap"
    ];

    public static readonly string[] CropWritableRasterExtensions =
    [
        ".jpg", ".jpeg", ".jpe", ".jfif", ".jif", ".png", ".apng", ".gif", ".webp",
        ".heic", ".heif", ".hif", ".avif", ".jxl", ".tif", ".tiff", ".bmp", ".dib",
        ".ico", ".cur", ".hdp", ".jxr", ".wdp", ".wbmp",
        ".tga", ".targa", ".pcx", ".dds", ".qoi", ".exr", ".hdr",
        ".jp2", ".j2k", ".j2c", ".jpc", ".jpf", ".jpx", ".jpm", ".jpt", ".jps",
        ".pgx", ".dcx", ".pcd", ".pcds", ".vicar", ".viff", ".vips", ".six",
        ".sixel", ".farbfeld", ".ff", ".xpm", ".xbm", ".pbm", ".pgm", ".ppm",
        ".pnm", ".pam", ".pfm", ".miff", ".jng", ".ras", ".sun",
        ".fax", ".g3", ".g4"
    ];

    public static readonly HashSet<string> Extensions = new(
        CommonExtensions
            .Concat(DesignExtensions)
            .Concat(PortableAndScientificExtensions)
            .Concat(VectorExtensions)
            .Concat(DocumentPreviewExtensions)
            .Concat(ArchiveExtensions)
            .Concat(RawExtensions),
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> GhostscriptExtensions = new(
        DocumentPreviewExtensions,
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> RawExtensionSet = new(
        RawExtensions,
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> CropWritableRasterExtensionSet = new(
        CropWritableRasterExtensions,
        StringComparer.OrdinalIgnoreCase);

    public static string OpenDialogFilter => string.Join("|",
    [
        Strings.FormatsFilterSupportedFiles + "|" + ToFilter(Extensions.OrderBy(e => e, StringComparer.OrdinalIgnoreCase)),
        Strings.CodecCommonImages + "|" + ToFilter(CommonExtensions),
        Strings.CodecArchiveBooks + "|" + ToFilter(ArchiveExtensions),
        Strings.CodecDesignAndProduction + "|" + ToFilter(DesignExtensions),
        Strings.CodecCameraRAW + "|" + ToFilter(RawExtensions),
        Strings.FormatsFilterVectorAndDocument + "|" + ToFilter(VectorExtensions.Concat(DocumentPreviewExtensions)),
        Strings.FormatsFilterAllFiles + "|*.*"
    ]);

    public static string DropUnsupportedMessage => Strings.FormatsDropUnsupported;

    private static string ToFilter(IEnumerable<string> extensions)
        => string.Join(";", extensions.Select(e => "*" + e));

    public static bool IsSupported(string path)
        => Extensions.Contains(Path.GetExtension(path));

    public static bool IsSupportedExtension(string extension)
        => Extensions.Contains(Normalize(extension));

    public static bool RequiresGhostscript(string path)
        => GhostscriptExtensions.Contains(Path.GetExtension(path));

    public static bool RequiresGhostscriptExtension(string extension)
        => GhostscriptExtensions.Contains(Normalize(extension));

    public static bool IsArchive(string path)
        => ArchiveExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static bool IsArchiveExtension(string extension)
        => ArchiveExtensions.Contains(Normalize(extension), StringComparer.OrdinalIgnoreCase);

    public static bool IsRawExtension(string extension)
        => RawExtensionSet.Contains(Normalize(extension));

    public static bool IsCropWritableRaster(string path)
        => CropWritableRasterExtensionSet.Contains(Path.GetExtension(path));

    public static bool IsCropWritableRasterExtension(string extension)
        => CropWritableRasterExtensionSet.Contains(Normalize(extension));

    public static string FormatFamily(string path)
    {
        var ext = Path.GetExtension(path);
        if (GhostscriptExtensions.Contains(ext)) return Strings.FormatsFamilyDocument;
        if (ext.Equals(".psd", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".psb", StringComparison.OrdinalIgnoreCase)) return Strings.FormatsFamilyAdobeRaster;
        if (ext.Equals(".svg", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".svgz", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".emf", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".wmf", StringComparison.OrdinalIgnoreCase)) return Strings.FormatsFamilyVector;
        if (ArchiveExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) return Strings.FormatsFamilyArchiveBook;
        return Strings.FormatsFamilyImage;
    }

    /// <summary>
    /// Family label for an extension, the same names the codec table in About Images uses. Returns
    /// <c>null</c> when the extension is not recognized; callers should display a generic
    /// "unknown" message in that case.
    /// </summary>
    public static string? FamilyLabelForExtension(string extension)
    {
        var ext = Normalize(extension);
        if (string.IsNullOrEmpty(ext)) return null;

        if (CommonExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            return Strings.CodecCommonImages;
        if (DesignExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            return Strings.CodecDesignAndProduction;
        if (PortableAndScientificExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            return Strings.CodecPortableAndScientific;
        if (VectorExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            return Strings.CodecVectorPreviews;
        if (DocumentPreviewExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            return Strings.MainUiDocumentPreviews;
        if (ArchiveExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            return Strings.CodecArchiveBooks;
        if (RawExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            return Strings.CodecCameraRAW;
        return null;
    }

    /// <summary>
    /// Returns a short hint for a file type Images doesn't open, pointing at the program that does.
    /// Returns <c>null</c> when there's no specific guidance; the caller falls back to a generic
    /// "unsupported file type" message in that case.
    /// </summary>
    public static string? SuggestionForUnsupported(string extension)
    {
        var ext = Normalize(extension);
        if (string.IsNullOrEmpty(ext)) return null;

        return ext switch
        {
            ".mp4" or ".mov" or ".m4v" or ".mkv" or ".webm" or ".avi" or ".wmv"
                => Strings.FormatsUnsupportedVideo,

            ".mp3" or ".wav" or ".flac" or ".ogg" or ".aac" or ".m4a" or ".opus"
                => Strings.FormatsUnsupportedAudio,

            ".doc" or ".docx" or ".rtf" or ".odt" or ".pages"
                => Strings.FormatsUnsupportedWordProcessor,

            ".xls" or ".xlsx" or ".ods" or ".numbers"
                => Strings.FormatsUnsupportedSpreadsheet,

            ".ppt" or ".pptx" or ".odp" or ".key"
                => Strings.FormatsUnsupportedPresentation,

            ".txt" or ".md" or ".log" or ".json" or ".xml" or ".html" or ".htm"
                => Strings.FormatsUnsupportedText,

            ".indd" or ".idml" or ".cdr" or ".afphoto" or ".afdesign" or ".sketch"
                => Strings.FormatsUnsupportedDesignSuite,

            _ => null
        };
    }

    /// <summary>
    /// Returns a decode hint for a <em>supported</em> extension that failed to load, giving the
    /// user a concrete next step instead of a bare decode error. A missing Store extension and
    /// JPEG XL on an older Windows get their own card before this, so these hints cover files
    /// the decoder tried and couldn't read. Returns null when no format-specific advice applies
    /// (the generic fallback handles it).
    /// </summary>
    public static string? SuggestionForDecodeFailure(string extension)
    {
        var ext = extension.TrimStart('.').ToLowerInvariant();
        return ext switch
        {
            "heic" or "heif" or "hif" => Strings.FormatsDecodeHeif,

            "avif" => Strings.FormatsDecodeAvif,

            "cr2" or "cr3" or "nef" or "nrw" or "arw" or "rw2" or "orf" or "raf"
                or "dng" or "raw" or "rwz" or "erf" or "3fr" or "mef" or "pef"
                or "srw" or "x3f" or "srf" or "mrw"
                => Strings.FormatsDecodeRaw,

            "psd" or "psb" => Strings.FormatsDecodePsd,

            "tif" or "tiff" => Strings.FormatsDecodeTiff,

            "svg" or "svgz" => Strings.FormatsDecodeSvg,

            "xcf" => Strings.FormatsDecodeXcf,

            "kra" => Strings.FormatsDecodeKrita,

            "exr" => Strings.FormatsDecodeExr,

            "pdf" or "ps" or "ps2" or "ps3" or "eps" or "epsf" or "epsi" or "ai"
                => Strings.FormatsDecodeDocument,

            "zip" or "cbz" or "rar" or "cbr" or "7z" or "cb7" => Strings.FormatsDecodeArchive,

            _ => null
        };
    }

    private static string Normalize(string extension)
    {
        if (string.IsNullOrEmpty(extension)) return string.Empty;
        return extension.StartsWith('.') ? extension.ToLowerInvariant() : "." + extension.ToLowerInvariant();
    }
}
