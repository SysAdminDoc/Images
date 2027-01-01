using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using ImageMagick;
using ImageMagick.Formats;

namespace Images.Services;

/// <summary>
/// Central entry point for file-backed ImageMagick reads. SVG is pinned to ImageMagick's
/// in-process MSVG coder so disabling all external delegates does not silently route it through
/// Inkscape; gzip-wrapped SVGZ is decompressed in managed code before that same coder is used.
/// Every SVG goes through <see cref="SvgSanitizer"/> first, so read files here and never by name.
/// Files are read as streams, which hides their name from ImageMagick. Formats it can't tell from
/// their content need the extension passed along as a hint: see <see cref="Decode"/>.
/// Cameras store a photo the way the sensor was held and add a tag that says how to turn it. Every
/// picture read here is already turned, so its pixels are what people see. Only <see cref="Ping"/>
/// describes the file as stored.
/// </summary>
public static class MagickSafeReader
{
    // Follows the caller across folder workers, but never into a decode host or a parallel test.
    internal static readonly AsyncLocal<Action<string>?> PathReadForTests = new();

    /// <summary>
    /// The most LibRaw may allocate for one RAW file's sensor data, in megabytes. ImageMagick's own
    /// setting is 8 GB, past the decode host's 3 GB job limit, so a file that asked for a huge buffer
    /// would end the host instead of failing as a damaged file. 2 GB still holds a 16-bit sensor of a
    /// gigapixel. ImageMagick 7.1.2-37 hands the setting to LibRaw only after libraw_unpack, so it
    /// takes effect once that order is fixed upstream.
    /// </summary>
    internal const int MaxRawMemoryMegabytes = 2048;

    /// <summary>
    /// Adds the LibRaw ceiling to the settings for one read, unless the caller set its own, and
    /// takes it off again afterwards, so a caller's settings come back as they were. Only the RAW
    /// coder reads it.
    /// </summary>
    internal sealed class RawMemoryCeiling : IDisposable
    {
        private const string Define = "max-raw-memory";
        private readonly bool _added;

        public RawMemoryCeiling(MagickReadSettings? settings)
        {
            Settings = settings ?? new MagickReadSettings();
            if (Settings.GetDefine(MagickFormat.Dng, Define) is null)
            {
                Settings.SetDefine(MagickFormat.Dng, Define, MaxRawMemoryMegabytes.ToString(CultureInfo.InvariantCulture));
                _added = true;
            }
        }

        public MagickReadSettings Settings { get; }

        public void Dispose()
        {
            if (_added)
                Settings.RemoveDefine(MagickFormat.Dng, Define);
        }
    }

    public static MagickImage Read(string path, MagickReadSettings? settings = null)
    {
        PathReadForTests.Value?.Invoke(path);
        CodecRuntime.Configure();
        using var ceiling = new RawMemoryCeiling(settings);
        var image = new MagickImage();
        try
        {
            ReadPath(image, path, ceiling.Settings);
            TurnUpright(image);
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

        using var ceiling = new RawMemoryCeiling(settings);
        var image = new MagickImage();
        try
        {
            ReadStream(image, stream, extension, ceiling.Settings);
            TurnUpright(image);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reads a camera RAW for developing. LibRaw demosaics it with the white balance asked for, in
    /// sRGB primaries and its usual 16-bit output curve, but without the brightening it does by
    /// default, which clips the brightest 1 % to white: the develop step brightens in linear light
    /// itself and keeps that detail. Without these options a RAW reads as it always has.
    /// </summary>
    internal static MagickImage ReadRawForDevelop(string path, RawWhiteBalance whiteBalance)
    {
        var settings = new MagickReadSettings();
        settings.SetDefines(new DngReadDefines
        {
            UseCameraWhiteBalance = whiteBalance == RawWhiteBalance.AsShot,
            UseAutoWhiteBalance = whiteBalance == RawWhiteBalance.Auto,
            DisableAutoBrightness = true,
            OutputColor = DngOutputColor.SRGB
        });
        return Read(path, settings);
    }

    /// <summary>True when the picture came out of LibRaw, not a JPEG or TIFF with a RAW name.</summary>
    internal static bool IsCameraRaw(IMagickImage<float> image)
        => image.Format != MagickFormat.Unknown &&
           MagickFormatInfo.Create(image.Format)?.ModuleFormat == MagickFormat.Dng;

    /// <summary>
    /// Draws an SVG with <paramref name="scale"/> times the pixels it has at its own size.
    /// </summary>
    internal static MagickImage ReadSvg(byte[] bytes, string extension, double scale)
    {
        CodecRuntime.Configure();

        var image = new MagickImage();
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            ReadSvg(image, stream, extension, WithMsvgFormat(null, scale));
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
        PathReadForTests.Value?.Invoke(path);
        CodecRuntime.Configure();

        // The native SVG delegate selected by extension is intentionally disabled. A full MSVG
        // read is still resource-bounded and is the only trustworthy way to obtain its dimensions.
        if (IsSvg(path))
            return Read(path);

        using var stream = OpenSharedRead(path);
        return Ping(stream, Path.GetExtension(path), settings);
    }

    /// <summary>Reads the header of any format but SVG, which has none.</summary>
    internal static MagickImage Ping(Stream stream, string extension, MagickReadSettings? settings = null)
    {
        CodecRuntime.Configure();

        var image = new MagickImage();
        try
        {
            Decode(stream, extension, settings, (input, named) =>
            {
                if (named is null)
                    image.Ping(input);
                else
                    image.Ping(input, named);
                return image;
            });
            if (image.Format == MagickFormat.WebP)
                AddWebPExif(image, stream);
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
        PathReadForTests.Value?.Invoke(path);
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
        using var ceiling = new RawMemoryCeiling(settings);
        var frames = TurnUpright(Decode(stream, Path.GetExtension(path), ceiling.Settings, (input, named) => named is null
            ? new MagickImageCollection(input)
            : new MagickImageCollection(input, named)));
        LabelExrChromaticities(frames, stream, 0);
        return frames;
    }

    /// <summary>
    /// ImageMagick doesn't read an OpenEXR file's primaries, so they're taken from its header here:
    /// the "chromaticities" attribute, or Rec.709 when the file has none, as the format defines.
    /// </summary>
    private static void LabelExrChromaticities(IEnumerable<IMagickImage<float>> images, Stream stream, long start)
    {
        float[]? chromaticities = null;
        foreach (var image in images)
        {
            if (image.Format != MagickFormat.Exr)
                continue;
            if (chromaticities is null)
            {
                stream.Position = start;
                chromaticities = SceneChromaticities.ReadExr(stream) ?? [.. SceneChromaticities.Rec709];
            }
            SceneChromaticities.Apply(image, chromaticities);
        }
    }

    public static MagickImageCollection ReadCollection(byte[] bytes, MagickReadSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        // Ensure the native coder allowlist and resource limits are installed before any decode,
        // so multi-frame reads cannot reach ImageMagick with the policy uninitialized regardless
        // of caller order. Animations are never SVG, so the MSVG special-casing does not apply.
        CodecRuntime.Configure();
        using var stream = new MemoryStream(bytes, writable: false);
        using var ceiling = new RawMemoryCeiling(settings);
        return TurnUpright(new MagickImageCollection(stream, ceiling.Settings));
    }

    /// <summary>Reads the size of every frame without decoding the pictures.</summary>
    internal static MagickImageCollection PingCollection(byte[] bytes)
    {
        CodecRuntime.Configure();
        var frames = new MagickImageCollection();
        try
        {
            frames.Ping(bytes);
            return frames;
        }
        catch
        {
            frames.Dispose();
            throw;
        }
    }

    // The WebP decoder skips the tags when it only reads the header.
    private static void AddWebPExif(MagickImage image, Stream stream)
    {
        const int maxLength = 8 * 1024 * 1024;

        Span<byte> header = stackalloc byte[8];
        for (long position = 12; position + header.Length <= stream.Length;)
        {
            stream.Position = position;
            stream.ReadExactly(header);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            // It never reports the tags of an animation, so those stay out here too.
            if (header.StartsWith("ANIM"u8))
                return;

            if (header.StartsWith("EXIF"u8))
            {
                if (length > Math.Min(maxLength, stream.Length - stream.Position))
                    return;

                var data = new byte[length];
                stream.ReadExactly(data);
                var exif = CodecMetadata.CreateExif(data);
                image.SetProfile(exif);
                if (exif.GetValue(ExifTag.Orientation)?.Value is { } orientation)
                    image.Orientation = (Orientation)orientation;
                return;
            }

            position += header.Length + length + (length & 1);
        }
    }

    /// <summary>True when the picture is stored sideways, upside down or mirrored.</summary>
    internal static bool IsTurned(IMagickImage<float> image)
        => image.Orientation is not (Orientation.Undefined or Orientation.TopLeft);

    /// <summary>The size people see, for a picture that came from <see cref="Ping"/>.</summary>
    internal static (uint Width, uint Height) GetUprightSize(IMagickImage<float> header)
        => header.Orientation is Orientation.LeftTop or Orientation.RightTop or
            Orientation.RightBottom or Orientation.LeftBottom
            ? (header.Height, header.Width)
            : (header.Width, header.Height);

    private static void TurnUpright(IMagickImage<float> image)
    {
        if (!IsTurned(image))
            return;

        image.AutoOrient();
        // Some turns leave a canvas offset behind, and a later crop would miss the picture.
        image.ResetPage();
    }

    private static MagickImageCollection TurnUpright(MagickImageCollection images)
    {
        try
        {
            foreach (var image in images)
                TurnUpright(image);
            return images;
        }
        catch
        {
            images.Dispose();
            throw;
        }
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
        PathReadForTests.Value?.Invoke(path);
        CodecRuntime.Configure();
        if (IsSvg(path)) return 1;

        using var stream = OpenSharedRead(path);
        return Decode(stream, Path.GetExtension(path), settings, (input, named) =>
        {
            var frames = named is null
                ? MagickImageInfo.ReadCollection(input)
                : MagickImageInfo.ReadCollection(input, named);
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
        Func<Stream, MagickReadSettings?, T> decode)
    {
        // A Krita file is read from the flattened PNG inside it (V140-365).
        if (KritaDocument.IsKrita(extension))
        {
            using var merged = KritaDocument.OpenMergedImage(stream);
            return Decode(merged, ".png", settings, decode);
        }

        var format = FormatFromExtension(extension);
        if (format is null || !stream.CanSeek)
            return decode(stream, settings);

        var start = stream.Position;
        var extensionFirst = SupportedImageFormats.IsRawExtension(extension);
        try
        {
            return extensionFirst ? DecodeAs(format.Value) : decode(stream, settings);
        }
        catch (MagickException ex) when (extensionFirst || ex is MagickMissingDelegateErrorException)
        {
            stream.Position = start;
            return extensionFirst ? decode(stream, settings) : DecodeAs(format.Value);
        }

        T DecodeAs(MagickFormat named)
        {
            var hinted = settings ?? new MagickReadSettings();
            var original = hinted.Format;
            hinted.Format = named;
            try
            {
                return decode(stream, hinted);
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

    /// <summary>
    /// Every read of a picture's file goes through here. In the decode host that is the file the
    /// viewer handed over (V140-273), since the host can't open the user's files by name.
    /// </summary>
    internal static FileStream OpenSharedRead(string path, FileOptions options = FileOptions.None)
        => HandedFile.TryOpen(path) ?? new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, options);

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
            var start = stream.CanSeek ? stream.Position : -1;
            Decode(stream, extension, settings, (input, named) =>
            {
                if (named is null)
                    image.Read(input);
                else
                    image.Read(input, named);
                return image;
            });
            if (start >= 0)
                LabelExrChromaticities([image], stream, start);
            return;
        }

        ReadSvg(image, stream, extension, WithMsvgFormat(settings));
    }

    private static void ReadSvg(MagickImage image, Stream stream, string extension, MagickReadSettings settings)
    {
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

    private static MagickReadSettings WithMsvgFormat(MagickReadSettings? settings, double scale = 1)
    {
        settings ??= new MagickReadSettings();
        settings.Format = MagickFormat.Msvg;
        // Keep CSS pixel dimensions stable. MSVG otherwise treats caller density as a physical
        // scale factor, unlike the prior delegate-backed path, and the same SVG changes size.
        settings.Density = new Density(96 * scale);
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
