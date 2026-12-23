using System.IO;
using System.IO.Compression;
using ImageMagick;

namespace Images.Services;

/// <summary>
/// Central entry point for file-backed ImageMagick reads. SVG is pinned to ImageMagick's
/// in-process MSVG coder so disabling all external delegates does not silently route it through
/// Inkscape; gzip-wrapped SVGZ is decompressed in managed code before that same coder is used.
/// Every SVG goes through <see cref="SvgSanitizer"/> first, so read files here and never by name.
/// Files are read as streams, which hides their name from ImageMagick. Formats it can't tell from
/// their content need the extension passed along as a hint: see <see cref="Decode"/>.
/// </summary>
public static class MagickSafeReader
{
    public static MagickImage Read(string path, MagickReadSettings? settings = null)
    {
        CodecRuntime.Configure();
        var image = new MagickImage();
        try
        {
            ReadPath(image, path, settings);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    public static MagickImage Read(byte[] bytes, string extension, MagickReadSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        using var stream = new MemoryStream(bytes, writable: false);
        return Read(stream, extension, settings);
    }

    public static MagickImage Read(Stream stream, string extension, MagickReadSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        CodecRuntime.Configure();

        var image = new MagickImage();
        try
        {
            ReadStream(image, stream, extension, settings);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    public static MagickImage Ping(string path)
        => Ping(path, settings: null);

    public static MagickImage Ping(string path, MagickReadSettings? settings)
    {
        CodecRuntime.Configure();

        // The native SVG delegate selected by extension is intentionally disabled. A full MSVG
        // read is still resource-bounded and is the only trustworthy way to obtain its dimensions.
        if (IsSvg(path))
            return Read(path);

        var image = new MagickImage();
        try
        {
            using var stream = OpenSharedRead(path);
            Decode(stream, Path.GetExtension(path), settings, named =>
            {
                if (named is null)
                    image.Ping(stream);
                else
                    image.Ping(stream, named);
                return image;
            });
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    public static MagickImageCollection ReadCollection(string path, MagickReadSettings? settings = null)
    {
        CodecRuntime.Configure();

        if (IsSvg(path))
        {
            var collection = new MagickImageCollection();
            try
            {
                collection.Add(Read(path, settings));
                return collection;
            }
            catch
            {
                collection.Dispose();
                throw;
            }
        }

        using var stream = OpenSharedRead(path);
        return Decode(stream, Path.GetExtension(path), settings, named => named is null
            ? new MagickImageCollection(stream)
            : new MagickImageCollection(stream, named));
    }

    public static MagickImageCollection ReadCollection(byte[] bytes, MagickReadSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        // Ensure the native coder allowlist and resource limits are installed before any decode,
        // so multi-frame reads cannot reach ImageMagick with the policy uninitialized regardless
        // of caller order. Animations are never SVG, so the MSVG special-casing does not apply.
        CodecRuntime.Configure();
        using var stream = new MemoryStream(bytes, writable: false);
        return settings is null
            ? new MagickImageCollection(stream)
            : new MagickImageCollection(stream, settings);
    }

    /// <summary>
    /// Turns every animation frame into a full picture with the earlier frames underneath it.
    /// </summary>
    public static void Coalesce(MagickImageCollection frames)
    {
        // A frame without an alpha channel that doesn't fill the canvas would otherwise have its
        // clear surroundings painted in a solid color.
        foreach (var frame in frames)
        {
            if (!frame.HasAlpha)
                frame.Alpha(AlphaAction.Set);
        }

        frames.Coalesce();
    }

    public static int CountFrames(string path, MagickReadSettings? settings = null)
    {
        CodecRuntime.Configure();
        if (IsSvg(path)) return 1;

        using var stream = OpenSharedRead(path);
        return Decode(stream, Path.GetExtension(path), settings, named =>
        {
            var frames = named is null
                ? MagickImageInfo.ReadCollection(stream)
                : MagickImageInfo.ReadCollection(stream, named);
            return Math.Max(1, frames.Count());
        });
    }

    /// <summary>
    /// Runs a stream decode and supplies the format the extension stands for when the content
    /// isn't enough. Camera RAW is tried by extension first: most RAW files are TIFF containers,
    /// so content alone picks the TIFF decoder, which fails or returns the small preview. Every
    /// other format trusts the content and falls back to the extension only when nothing matched
    /// (ICO, CUR, TGA, PICT, SIXEL and similar have no signature).
    /// </summary>
    private static T Decode<T>(
        Stream stream,
        string extension,
        MagickReadSettings? settings,
        Func<MagickReadSettings?, T> decode)
    {
        var format = FormatFromExtension(extension);
        if (format is null || !stream.CanSeek)
            return decode(settings);

        var start = stream.Position;
        var extensionFirst = SupportedImageFormats.IsRawExtension(extension);
        try
        {
            return extensionFirst ? DecodeAs(format.Value) : decode(settings);
        }
        catch (MagickException ex) when (extensionFirst || ex is MagickMissingDelegateErrorException)
        {
            stream.Position = start;
            return extensionFirst ? decode(settings) : DecodeAs(format.Value);
        }

        T DecodeAs(MagickFormat named)
        {
            var hinted = settings ?? new MagickReadSettings();
            var original = hinted.Format;
            hinted.Format = named;
            try
            {
                return decode(hinted);
            }
            finally
            {
                hinted.Format = original;
            }
        }
    }

    private static MagickFormat? FormatFromExtension(string extension)
    {
        var normalized = NormalizeExtension(extension);
        if (!SupportedImageFormats.IsSupportedExtension(normalized) ||
            SupportedImageFormats.RequiresGhostscriptExtension(normalized) ||
            SupportedImageFormats.IsArchiveExtension(normalized))
            return null;

        return normalized.ToLowerInvariant() switch
        {
            ".targa" => MagickFormat.Tga,
            ".six" => MagickFormat.Sixel,
            ".pct" => MagickFormat.Pict,
            ".g3" or ".g4" => MagickFormat.Fax,
            var known when Enum.TryParse<MagickFormat>(known[1..], ignoreCase: true, out var format) => format,
            // RAW extensions without a coder of their own share LibRaw, which reads the content.
            var raw when SupportedImageFormats.IsRawExtension(raw) => MagickFormat.Dng,
            _ => null
        };
    }

    internal static FileStream OpenSharedRead(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static void ReadPath(MagickImage image, string path, MagickReadSettings? settings)
    {
        using var file = OpenSharedRead(path);
        ReadStream(image, file, Path.GetExtension(path), settings);
    }

    private static void ReadStream(
        MagickImage image,
        Stream stream,
        string extension,
        MagickReadSettings? settings)
    {
        if (!IsSvgExtension(extension))
        {
            Decode(stream, extension, settings, named =>
            {
                if (named is null)
                    image.Read(stream);
                else
                    image.Read(stream, named);
                return image;
            });
            return;
        }

        settings = WithMsvgFormat(settings);
        if (!NormalizeExtension(extension).Equals(".svgz", StringComparison.OrdinalIgnoreCase))
        {
            using var svg = SvgSanitizer.Sanitize(stream);
            image.Read(svg, settings);
            return;
        }

        using var gzip = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true);
        using var unpackedSvg = SvgSanitizer.Sanitize(gzip);
        image.Read(unpackedSvg, settings);
    }

    private static MagickReadSettings WithMsvgFormat(MagickReadSettings? settings)
    {
        settings ??= new MagickReadSettings();
        settings.Format = MagickFormat.Msvg;
        // Keep CSS pixel dimensions stable. MSVG otherwise treats caller density as a physical
        // scale factor, unlike the prior delegate-backed path, and the same SVG changes size.
        settings.Density = new Density(96);
        return settings;
    }

    internal static bool IsSvg(string path)
        => IsSvgExtension(Path.GetExtension(path));

    private static bool IsSvgExtension(string extension)
    {
        var normalized = NormalizeExtension(extension);
        return normalized.Equals(".svg", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals(".svgz", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return string.Empty;
        return extension.StartsWith(".", StringComparison.Ordinal) ? extension : "." + extension;
    }
}
