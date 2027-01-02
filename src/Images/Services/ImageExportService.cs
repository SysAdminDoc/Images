using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public sealed record ImageExportResult(string OutputPath, C2paExportHandoff C2paHandoff)
{
    /// <summary>The quality and size used when the export had a size limit; null without one.</summary>
    public ExportSizeFit? SizeFit { get; init; }
}

public static class ImageExportService
{
    private const int AtomicMoveAttempts = 5;
    private static readonly TimeSpan AtomicMoveRetryDelay = TimeSpan.FromMilliseconds(60);
    public static readonly string[] ExportExtensions =
    [
        ".jpg", ".jpeg", ".jpe", ".jfif", ".jif", ".png", ".webp", ".avif", ".jxl",
        ".tif", ".tiff", ".bmp", ".dib", ".gif",
        ".psd", ".psb", ".tga", ".targa", ".dds",
        ".qoi", ".exr", ".hdr", ".jp2", ".j2k", ".j2c", ".jpc", ".jpm",
        ".jps", ".ppm", ".pgm", ".pbm", ".pnm", ".pam", ".pfm", ".xpm", ".xbm",
        ".miff", ".jng", ".wbmp", ".farbfeld", ".ff", ".dcx", ".pcx",
        ".pcd", ".pcds", ".pgx", ".six", ".sixel", ".vicar", ".viff", ".vips"
    ];

    public static string ExportFilter => string.Join("|",
    [
        "JPEG|*.jpg;*.jpeg;*.jpe;*.jfif;*.jif",
        "PNG|*.png",
        "WebP|*.webp",
        "AVIF|*.avif",
        "JPEG XL|*.jxl",
        "TIFF|*.tif;*.tiff",
        "BMP|*.bmp;*.dib",
        "GIF|*.gif",
        "Photoshop|*.psd;*.psb",
        "TGA|*.tga;*.targa",
        "DDS|*.dds",
        "QOI|*.qoi",
        "OpenEXR|*.exr",
        "Radiance HDR|*.hdr",
        "JPEG 2000|*.jp2;*.j2k;*.j2c;*.jpc;*.jpm;*.jps",
        Strings.ExportFilterPortableBitmap + "|*.ppm;*.pgm;*.pbm;*.pnm;*.pam;*.pfm",
        "X11 / Magick|*.xpm;*.xbm;*.miff;*.jng;*.wbmp;*.farbfeld;*.ff",
        Strings.ExportFilterProductionScientific + "|*.dcx;*.pcx;*.pcd;*.pcds;*.pgx;*.six;*.sixel;*.vicar;*.viff;*.vips",
        Strings.ExportFilterAllFiles + "|*.*"
    ]);

    public static string NormalizeExportExtension(string currentExtension)
    {
        var ext = currentExtension.ToLowerInvariant();
        var format = ResolveMagickFormat(ext);
        return format is not null && CanWrite(format.Value) ? ext : ".png";
    }

    private static readonly HashSet<string> LosslessExportExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".tif", ".tiff", ".bmp", ".dib"
    };

    /// <summary>
    /// V140-267: the extension a save dialog starts with. A picture with a Redact box starts as PNG
    /// unless the source already saves losslessly, so the box keeps its exact edges.
    /// </summary>
    public static string DefaultExportExtension(string sourcePath, IEnumerable<EditOperation> operations)
    {
        var extension = NormalizeExportExtension(Path.GetExtension(sourcePath));
        return ImageAnnotationService.ContainsRedaction(operations) && !LosslessExportExtensions.Contains(extension)
            ? ".png"
            : extension;
    }

    public static MagickFormat? TryResolveFormat(string extension)
    {
        var normalized = extension.ToLowerInvariant();
        if (!MagickSecurityPolicy.IsWriteTargetAllowed(normalized))
            return null;

        return ResolveMagickFormat(normalized);
    }

    public static string ResolveWritablePath(string requestedPath)
        => ResolveWritableTarget(requestedPath).Path;

    public static string Save(BitmapSource source, string path)
        => Save(source, path, 92);

    public static string Save(BitmapSource source, string path, uint quality)
        => Save(source, path, quality, maxWidth: 0, maxHeight: 0);

    public static string Save(BitmapSource source, string path, uint quality, int maxWidth, int maxHeight)
        => Save(source, path, quality, maxWidth, maxHeight, encoderSettings: null);

    /// <summary>
    /// With <paramref name="encoderSettings"/> and a staged, hash-good encoder for the target format,
    /// the bundled encoder writes the file; otherwise Magick.NET does, exactly as without settings.
    /// </summary>
    internal static string Save(
        BitmapSource source,
        string path,
        uint quality,
        int maxWidth,
        int maxHeight,
        ExportEncoderSettings? encoderSettings,
        Func<ExportEncoderKind, ExportEncoderStatus>? inspectEncoder = null,
        ExportEncoderProcessRunner? encoderRunner = null,
        ExportOriginal? original = null,
        bool keepMetadata = true)
        => SaveCore(source, path, quality, maxWidth, maxHeight, encoderSettings, inspectEncoder, encoderRunner, original, keepMetadata, maxBytes: 0).Path;

    /// <param name="maxBytes">Above 0, the file is kept at or under this many bytes, or nothing is written.</param>
    private static (string Path, ExportSizeFit? Fit) SaveCore(
        BitmapSource source,
        string path,
        uint quality,
        int maxWidth,
        int maxHeight,
        ExportEncoderSettings? encoderSettings,
        Func<ExportEncoderKind, ExportEncoderStatus>? inspectEncoder,
        ExportEncoderProcessRunner? encoderRunner,
        ExportOriginal? original,
        bool keepMetadata,
        long maxBytes)
    {
        var target = ResolveWritableTarget(path);

        using var image = TryReadOriginal(original, out var regions) ?? ToMagickImage(source);
        ApplyResize(image, Math.Max(0, maxWidth), Math.Max(0, maxHeight));

        var clampedQuality = Math.Clamp(quality, 1, 100);
        PrepareForWrite(image, target.Format, clampedQuality, regions);
        if (!keepMetadata)
            StripPhotoMetadata(image);

        var encoder = ChooseEncoder(Path.GetExtension(target.Path), encoderSettings, inspectEncoder);
        if (maxBytes > 0)
        {
            var fit = ExportSizeLimit.FitOrThrow(image, clampedQuality, maxBytes, SizeLimitEncoder(encoder, encoderSettings, encoderRunner));
            WriteAtomically(target.Path, stream => stream.Write(fit.Bytes));
            return (target.Path, fit);
        }

        if (encoder is null)
        {
            WriteAtomically(target.Path, image);
        }
        else
        {
            var encoded = ExportEncoderService.Encode(image, encoder, encoderSettings!, (int)clampedQuality, encoderRunner);
            WriteAtomically(target.Path, stream => stream.Write(encoded));
        }

        return (target.Path, null);
    }

    /// <summary>
    /// V50-22: the picture an export starts from (the original with its edits when it can be read,
    /// else the screen picture), resized. Best-of clones it for every try.
    /// </summary>
    internal static MagickImage PrepareBase(BitmapSource source, ExportOriginal? original, int maxWidth, int maxHeight, out RegionMap? regions)
    {
        var image = TryReadOriginal(original, out regions) ?? ToMagickImage(source);
        ApplyResize(image, Math.Max(0, maxWidth), Math.Max(0, maxHeight));
        return image;
    }

    /// <summary>V50-22: readies one best-of try the way <see cref="SaveCore"/> readies an export.</summary>
    internal static void PrepareCandidate(MagickImage image, MagickFormat format, uint quality, RegionMap? regions, bool keepMetadata)
    {
        PrepareForWrite(image, format, Math.Clamp(quality, 1, 100), regions);
        if (!keepMetadata)
            StripPhotoMetadata(image);
    }

    /// <summary>
    /// V140-190: how a size-limited export measures each try. These are the bytes that get written,
    /// metadata included, so the size checked is the size saved.
    /// </summary>
    internal static Func<IMagickImage<float>, uint, byte[]> SizeLimitEncoder(
        ExportEncoderStatus? encoder,
        ExportEncoderSettings? encoderSettings,
        ExportEncoderProcessRunner? encoderRunner)
        => encoder is null
            ? (image, quality) =>
            {
                image.Quality = quality;
                using var stream = new MemoryStream();
                CodecMetadata.Write([image], stream, image.Write);
                return stream.ToArray();
            }
            : (image, quality) => ExportEncoderService.Encode(image, encoder, encoderSettings!, (int)quality, encoderRunner);

    /// <summary>
    /// Reads the file an export comes from and replays its saved edits, so the color profile, EXIF
    /// and bit depth carry over instead of the 8-bit picture on screen. Null when the file can't be
    /// read this way; the caller then falls back to the screen bitmap.
    /// </summary>
    internal static MagickImage? TryReadOriginal(ExportOriginal? original, out RegionMap? regions)
    {
        regions = null;
        if (original is null || !CanPreserveMetadataCopy(original.Path))
            return null;

        MagickImage? image = null;
        try
        {
            var path = Path.GetFullPath(original.Path);
            image = MagickSafeReader.Read(
                path,
                original.PageIndex > 0 ? new MagickReadSettings { FrameIndex = (uint)original.PageIndex, FrameCount = 1 } : null);
            CodecMetadata.Restore(path, [image], original.PageIndex);
            regions = NonDestructiveEditService.ApplyOperations(image, original.Operations);
            return image;
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            image?.Dispose();
            regions = null;
            Log.For<ExportOriginal>().LogInformation(ex, "Export falls back to the screen picture for {Path}", original.Path);
            return null;
        }
    }

    /// <summary>Drops EXIF, IPTC and XMP. The color profile stays so the colors still read right.</summary>
    internal static void StripPhotoMetadata(IMagickImage<float> image)
    {
        foreach (var name in new[] { "exif", "iptc", "xmp", "8bim" })
            image.RemoveProfile(name);
    }

    /// <summary>The staged encoder to use for this extension, or null to stay on Magick.NET.</summary>
    internal static ExportEncoderStatus? ChooseEncoder(
        string extension,
        ExportEncoderSettings? encoderSettings,
        Func<ExportEncoderKind, ExportEncoderStatus>? inspectEncoder = null)
    {
        if (encoderSettings is null || ExportEncoderRuntime.KindForExtension(extension) is not { } kind)
            return null;

        var status = (inspectEncoder ?? ExportEncoderRuntime.Inspect)(kind);
        return status.Available ? status : null;
    }

    public static ImageExportResult SaveWithC2paHandoff(
        BitmapSource source,
        string? sourcePath,
        string path,
        uint quality = 92,
        int maxWidth = 0,
        int maxHeight = 0)
        => SaveWithC2paHandoff(
            source,
            sourcePath,
            path,
            quality,
            maxWidth,
            maxHeight,
            planC2paExport: null);

    /// <summary>Export copy with the per-format controls of the bundled encoders.</summary>
    public static ImageExportResult SaveWithC2paHandoff(
        BitmapSource source,
        string? sourcePath,
        string path,
        uint quality,
        int maxWidth,
        int maxHeight,
        ExportEncoderSettings encoderSettings)
        => SaveWithC2paHandoff(
            source,
            sourcePath,
            path,
            quality,
            maxWidth,
            maxHeight,
            planC2paExport: null,
            encoderSettings);

    internal static ImageExportResult SaveWithC2paHandoff(
        BitmapSource source,
        string? sourcePath,
        string path,
        uint quality,
        int maxWidth,
        int maxHeight,
        Func<string?, string, C2paExportHandoff>? planC2paExport,
        ExportEncoderSettings? encoderSettings = null,
        Func<ExportEncoderKind, ExportEncoderStatus>? inspectEncoder = null,
        ExportEncoderProcessRunner? encoderRunner = null,
        ExportOriginal? original = null,
        bool keepMetadata = true,
        long maxBytes = 0)
    {
        var target = ResolveWritableTarget(path);
        var c2pa = (planC2paExport ?? C2paManifestService.PlanExportHandoff)(
            sourcePath,
            Path.GetExtension(target.Path));
        var (savedPath, fit) = SaveCore(source, target.Path, quality, maxWidth, maxHeight, encoderSettings, inspectEncoder, encoderRunner, original, keepMetadata, maxBytes);
        return new ImageExportResult(savedPath, c2pa) { SizeFit = fit };
    }

    /// <summary>
    /// The edits on a decoded picture. A RAW develop step works on the RAW data instead, so it is
    /// left to <see cref="RawDevelopService"/> and <paramref name="source"/> should already show it.
    /// </summary>
    /// <remarks>
    /// With <paramref name="sourcePath"/>, Redact boxes count blocks from the corner of the file as
    /// stored, the way the saved copy does, on a photo turned upright by its orientation tag (V140-367).
    /// </remarks>
    public static BitmapSource RenderPreview(BitmapSource source, IReadOnlyList<EditOperation> operations, string? sourcePath = null)
        => RenderPreview(source, operations, sourcePath, out _);

    /// <summary>
    /// <see cref="RenderPreview(BitmapSource, IReadOnlyList{EditOperation}, string?)"/>, with where the
    /// edits moved the picture's points (V140-376), or null when no edit changed the picture.
    /// </summary>
    internal static BitmapSource RenderPreview(
        BitmapSource source, IReadOnlyList<EditOperation> operations, string? sourcePath, out RegionMap? regions)
    {
        regions = null;
        if (!operations.Any(operation => operation.Enabled && !RawDevelopService.IsDevelopKind(operation.Kind)))
            return source;

        using var image = ToMagickImage(source);
        // A comic page isn't the archive's picture, and a RAW is turned while LibRaw develops it.
        var orientation = sourcePath is null ||
            SupportedImageFormats.IsArchive(sourcePath) ||
            SupportedImageFormats.IsRawExtension(Path.GetExtension(sourcePath))
                ? (int?)null
                : ImageAnnotationService.StoredOrientationOf(sourcePath);
        regions = NonDestructiveEditService.ApplyOperations(image, operations, orientation);
        return ToBitmapSource(image);
    }

    public static string Save(string sourcePath, string path, IReadOnlyList<EditOperation> operations, int pageIndex = 0)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            throw new ArgumentException(Strings.ExportSourcePathRequired, nameof(sourcePath));

        var normalizedSourcePath = Path.GetFullPath(sourcePath);
        if (!File.Exists(normalizedSourcePath))
            throw new IOException(Strings.ExportSourceMissing);

        var target = ResolveWritableTarget(path);

        using var image = ReadDevelopedRaw(normalizedSourcePath, operations, pageIndex) ?? MagickSafeReader.Read(
            normalizedSourcePath,
            pageIndex > 0 ? new MagickReadSettings { FrameIndex = (uint)pageIndex, FrameCount = 1 } : null);
        CodecMetadata.Restore(normalizedSourcePath, [image], pageIndex);
        var regions = NonDestructiveEditService.ApplyOperations(image, operations);
        PrepareForWrite(image, target.Format, 92, regions);

        WriteAtomically(target.Path, image);
        return target.Path;
    }

    // A develop step starts from the RAW data, not from a picture LibRaw already rendered.
    private static MagickImage? ReadDevelopedRaw(string sourcePath, IReadOnlyList<EditOperation> operations, int pageIndex)
        => pageIndex == 0 &&
           RawDevelopService.CanDevelop(sourcePath) &&
           RawDevelopService.FindPlan(operations) is { } develop
            ? RawDevelopService.ReadDeveloped(sourcePath, develop)
            : null;

    public static ImageExportResult SaveWithC2paHandoff(
        string sourcePath,
        string path,
        IReadOnlyList<EditOperation> operations,
        int pageIndex = 0)
        => SaveWithC2paHandoff(sourcePath, path, operations, planC2paExport: null, pageIndex);

    internal static ImageExportResult SaveWithC2paHandoff(
        string sourcePath,
        string path,
        IReadOnlyList<EditOperation> operations,
        Func<string?, string, C2paExportHandoff>? planC2paExport,
        int pageIndex = 0)
    {
        var target = ResolveWritableTarget(path);
        var c2pa = (planC2paExport ?? C2paManifestService.PlanExportHandoff)(
            sourcePath,
            Path.GetExtension(target.Path));
        var savedPath = Save(sourcePath, target.Path, operations, pageIndex);
        return new ImageExportResult(savedPath, c2pa);
    }

    /// <summary>
    /// Saves an unedited copy of the current image. Prefers reloading the source file through
    /// Magick.NET so embedded EXIF/IPTC/XMP/ICC metadata is preserved; the BitmapSource pixel
    /// path (<paramref name="fallbackSource"/>) discards all of it and is used only when the
    /// source is not a Magick-readable raster file (clipboard paste, vector/RAW/layered format).
    /// <paramref name="pageIndex"/> picks the page of a multi-page file.
    /// </summary>
    public static ImageExportResult SaveCopyWithC2paHandoff(
        string? sourcePath,
        BitmapSource fallbackSource,
        string path,
        Func<string?, string, C2paExportHandoff>? planC2paExport = null,
        int pageIndex = 0)
    {
        if (CanPreserveMetadataCopy(sourcePath))
        {
            try
            {
                return SaveWithC2paHandoff(sourcePath!, path, Array.Empty<EditOperation>(), planC2paExport, pageIndex);
            }
            catch (Exception ex) when (ex is MagickException or IOException or InvalidOperationException)
            {
                // Fall back to the pixel copy for anything Magick cannot reload from disk.
            }
        }

        return SaveWithC2paHandoff(fallbackSource, sourcePath, path, 92, 0, 0, planC2paExport);
    }

    internal static bool CanPreserveMetadataCopy(string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return false;
        if (!File.Exists(sourcePath))
            return false;
        var extension = Path.GetExtension(sourcePath).ToLowerInvariant();
        return SupportedImageFormats.IsCropWritableRasterExtension(extension);
    }

    /// <summary>True when an edit can be written back into a file with this extension.</summary>
    internal static bool CanOverwrite(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        return SupportedImageFormats.IsCropWritableRasterExtension(extension) &&
               ResolveMagickFormat(extension) is { } format &&
               CanWrite(format);
    }

    /// <summary>
    /// True when a plain turn can be written back into this file: anything <see cref="CanOverwrite"/>
    /// takes, plus HEIF files, which turn by their rotation property even with no encoder for them.
    /// </summary>
    internal static bool CanTurnInPlace(string path)
        => CanOverwrite(path) || IsHeifExtension(Path.GetExtension(path).ToLowerInvariant());

    private static bool IsHeifExtension(string extension)
        => extension is ".heic" or ".heif" or ".hif" or ".avif";

    public static string Overwrite(string sourcePath, IReadOnlyList<EditOperation> operations)
        => Overwrite(sourcePath, operations, jpegTranRuntime: null, jpegTranProcessRunner: null);

    internal static string Overwrite(
        string sourcePath,
        IReadOnlyList<EditOperation> operations,
        bool allowLosslessJpegTrim,
        CancellationToken cancellationToken = default)
        => Overwrite(
            sourcePath,
            operations,
            jpegTranRuntime: null,
            jpegTranProcessRunner: null,
            allowLosslessJpegTrim,
            cancellationToken);

    /// <param name="cancellationToken">Checked up to the moment the new file replaces the old one;
    /// a cancel after that is too late and the write finishes.</param>
    internal static string Overwrite(
        string sourcePath,
        IReadOnlyList<EditOperation> operations,
        JpegTranRuntimeStatus? jpegTranRuntime,
        JpegTranProcessRunner? jpegTranProcessRunner,
        bool allowLosslessJpegTrim = false,
        CancellationToken cancellationToken = default)
        => OverwriteWithResult(sourcePath, operations, jpegTranRuntime, jpegTranProcessRunner, allowLosslessJpegTrim, cancellationToken).Path;

    internal static (string Path, string? DroppedParts) OverwriteWithResult(
        string sourcePath,
        IReadOnlyList<EditOperation> operations,
        JpegTranRuntimeStatus? jpegTranRuntime,
        JpegTranProcessRunner? jpegTranProcessRunner,
        bool allowLosslessJpegTrim,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(sourcePath))
            throw new ArgumentException(Strings.ExportSourcePathRequired, nameof(sourcePath));

        var normalizedSourcePath = Path.GetFullPath(sourcePath);
        if (!File.Exists(normalizedSourcePath))
            throw new IOException(Strings.ExportSourceMissing);

        var extension = Path.GetExtension(normalizedSourcePath).ToLowerInvariant();
        var format = ResolveMagickFormat(extension);
        // V140-387: with no HEIC encoder a HEIC file still turns in place, by its rotation property.
        if (!SupportedImageFormats.IsCropWritableRasterExtension(extension) || format is null
            || (!CanWrite(format.Value) && !IsHeifExtension(extension)))
            throw new InvalidOperationException(Strings.ExportOverwriteFlatRasterOnly);

        var layout = InPlaceImageFile.Inspect(normalizedSourcePath);
        if (layout != FrameLayout.Single)
        {
            OverwriteEveryFrame(normalizedSourcePath, layout, operations, cancellationToken);
            return (normalizedSourcePath, null);
        }

        JpegTranWriteResult losslessJpegTransform;
        int sourceOrientation;
        (uint Width, uint Height) uprightSize;
        using (var header = MagickSafeReader.Ping(normalizedSourcePath))
        {
            sourceOrientation = (int)header.Orientation;
            uprightSize = MagickSafeReader.GetUprightSize(header);
            losslessJpegTransform = TryOverwriteLosslessJpegTransform(
                normalizedSourcePath,
                operations,
                header,
                jpegTranRuntime ?? JpegTranRuntime.Inspect(),
                jpegTranProcessRunner,
                allowLosslessJpegTrim,
                cancellationToken);
        }

        if (losslessJpegTransform.Attempted)
        {
            if (losslessJpegTransform.Applied)
            {
                XmpRegions.MoveInSidecar(normalizedSourcePath, losslessJpegTransform.Regions, sourceOrientation: 1);
                return (normalizedSourcePath, losslessJpegTransform.DroppedParts);
            }

            throw new InvalidOperationException(losslessJpegTransform.Message);
        }

        // V140-387: a HEIF picture turns by its rotation property, so the coded picture isn't touched.
        if (sourceOrientation is (int)Orientation.Undefined or (int)Orientation.TopLeft
            && TryOverwriteLosslessHeifTurn(normalizedSourcePath, operations, uprightSize, cancellationToken) is { } heifRegions)
        {
            XmpRegions.MoveInSidecar(normalizedSourcePath, heifRegions, sourceOrientation: 1);
            return (normalizedSourcePath, null);
        }

        if (!CanWrite(format.Value))
            throw new InvalidOperationException(Strings.ExportHeifTurnOnly);

        // V140-338: the encoder writes one picture, so say what doesn't come along.
        var (hadGainMap, hadVideo) = JpegMetadataSegments.ReadExtraParts(normalizedSourcePath);
        using var image = MagickSafeReader.Read(normalizedSourcePath);
        CodecMetadata.Restore(normalizedSourcePath, [image]);
        var regions = NonDestructiveEditService.ApplyOperations(image, operations);
        var isLosslessWebP = format.Value == MagickFormat.WebP && image.Quality >= 100;
        PrepareForWrite(image, format.Value, isLosslessWebP ? 100u : 92u, regions);
        InPlaceImageFile.KeepCompression([image]);

        cancellationToken.ThrowIfCancellationRequested();
        var keptDate = ModifiedDatePolicy.Capture(normalizedSourcePath);
        WriteAtomically(normalizedSourcePath, image);
        XmpRegions.MoveInSidecar(normalizedSourcePath, regions, sourceOrientation);
        ModifiedDatePolicy.Stamp(normalizedSourcePath, keptDate);
        return (normalizedSourcePath, JpegTranWriteResult.DroppedNotice(hadGainMap, hadVideo));
    }

    /// <summary>
    /// Applies the edit to every frame of an animation or every page of a TIFF. Frame count,
    /// delays and loop count stay as they were. (The WebP encoder joins neighbors that look the
    /// same into one longer frame, which plays the same.) Pages can differ in size, so only
    /// turning whole pages is safe there.
    /// </summary>
    private static void OverwriteEveryFrame(string path, FrameLayout layout, IReadOnlyList<EditOperation> operations, CancellationToken cancellationToken)
    {
        var reason = operations.Any(operation => operation.Enabled && !TurnsWholePicture(operation))
            ? InPlaceImageFile.GetCropBlockReason(path, layout)
            : InPlaceImageFile.GetBlockReason(path, layout);
        if (reason is not null)
            throw new InPlaceEditRefusedException(reason);

        using var frames = InPlaceImageFile.ReadFrames(path, layout);
        if (layout == FrameLayout.Animation)
            MagickSafeReader.Coalesce(frames);

        RegionMap? firstFrame = null;
        foreach (var frame in frames)
        {
            var regions = NonDestructiveEditService.ApplyOperations((MagickImage)frame, operations);
            firstFrame ??= regions;
            EditedMetadata.Refresh(frame, regions);
        }

        // Not OptimizePlus(): it merges frames that look the same, which changes the count.
        if (frames[0].Format == MagickFormat.Gif)
            OptimizeGif(frames);

        InPlaceImageFile.KeepCompression(frames);
        cancellationToken.ThrowIfCancellationRequested();
        var keptDate = ModifiedDatePolicy.Capture(path);
        WriteAtomically(path, stream => InPlaceImageFile.Write(frames, stream));
        ModifiedDatePolicy.Stamp(path, keptDate);
        XmpRegions.MoveInSidecar(path, firstFrame, sourceOrientation: 0);
    }

    private static void OptimizeGif(MagickImageCollection frames)
    {
        var first = frames[0].Clone();
        frames.Optimize();

        // It trims the first frame too, and then many programs paint its clear edges in a solid color.
        first.GifDisposeMethod = frames[0].GifDisposeMethod;
        frames[0].Dispose();
        frames[0] = first;
    }

    private static bool TurnsWholePicture(EditOperation operation)
        => NormalizeEditKind(operation.Kind) switch
        {
            "rotate" => TryReadLosslessRotation(operation, out _),
            "flip-horizontal" or "flip-vertical" => true,
            _ => false
        };

    /// <summary>
    /// V140-387: a quarter turn of a HEIC, HEIF or AVIF file rewrites its rotation property, and the
    /// coded picture, its thumbnail and its auxiliary images stay as they were. Returns how face
    /// regions move, or null when the file takes the re-encode: a flip or any other edit, more than
    /// one edit, or boxes the editor can't change safely.
    /// </summary>
    private static RegionMap? TryOverwriteLosslessHeifTurn(
        string path,
        IReadOnlyList<EditOperation> operations,
        (uint Width, uint Height) uprightSize,
        CancellationToken cancellationToken)
    {
        if (!IsHeifExtension(Path.GetExtension(path).ToLowerInvariant()))
            return null;
        var enabled = operations.Where(operation => operation.Enabled).ToList();
        if (enabled.Count != 1 || NormalizeEditKind(enabled[0].Kind) != "rotate" || !TryReadLosslessRotation(enabled[0], out var rotation))
            return null;

        var edit = HeifRotationEditor.TryRotate(File.ReadAllBytes(path), (int)rotation / 90, out var reason);
        if (edit is null)
        {
            Log.For<RegionMap>().LogInformation("Re-encoding the turned HEIF file {Path}: {Reason}", path, reason);
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var keptDate = ModifiedDatePolicy.Capture(path);
        WriteAtomically(path, stream => stream.Write(edit.File));
        ModifiedDatePolicy.Stamp(path, keptDate);

        var regions = RegionMap.Start((int)uprightSize.Width, (int)uprightSize.Height);
        var (turnedWidth, turnedHeight) = rotation == LosslessJpegRotation.Rotate180
            ? uprightSize
            : (uprightSize.Height, uprightSize.Width);
        regions.Rotate((int)rotation, (int)turnedWidth, (int)turnedHeight);
        return regions;
    }

    private static JpegTranWriteResult TryOverwriteLosslessJpegTransform(
        string sourcePath,
        IReadOnlyList<EditOperation> operations,
        MagickImage header,
        JpegTranRuntimeStatus jpegTranRuntime,
        JpegTranProcessRunner? jpegTranProcessRunner,
        bool allowLosslessJpegTrim,
        CancellationToken cancellationToken)
    {
        var enabledOperations = operations.Where(operation => operation.Enabled).ToList();
        if (enabledOperations.Count != 1)
            return JpegTranWriteResult.NotAttempted(Strings.ExportLosslessNeedsOneOperation);

        var operation = enabledOperations[0];
        if (header.Format != MagickFormat.Jpeg)
            return JpegTranWriteResult.NotAttempted(Strings.ExportLosslessNeedsJpeg);
        if (MagickSafeReader.IsTurned(header))
            return JpegTranWriteResult.NotAttempted(Strings.ExportLosslessSkipsOrientation);

        return NormalizeEditKind(operation.Kind) switch
        {
            "crop" when TryReadCropSelection(operation, out var selection) =>
                JpegTranTransformService.TryApplyExactCrop(
                    sourcePath,
                    selection,
                    (int)header.Width,
                    (int)header.Height,
                    jpegTranRuntime,
                    jpegTranProcessRunner,
                    allowTrim: allowLosslessJpegTrim,
                    cancellationToken: cancellationToken),
            "crop" => JpegTranWriteResult.NotAttempted(Strings.ExportLosslessCropInvalid),
            "rotate" when TryReadLosslessRotation(operation, out var rotation) =>
                JpegTranTransformService.TryApplyExactRotation(
                    sourcePath,
                    rotation,
                    (int)header.Width,
                    (int)header.Height,
                    jpegTranRuntime,
                    jpegTranProcessRunner,
                    allowTrim: allowLosslessJpegTrim,
                    cancellationToken: cancellationToken),
            "rotate" => JpegTranWriteResult.NotAttempted(Strings.ExportLosslessRotateInvalid),
            _ => JpegTranWriteResult.NotAttempted(Strings.ExportLosslessUnsupportedOperation)
        };
    }

    internal static LosslessJpegCropPlan? TryPlanLosslessJpegCropTrimConfirmation(
        string sourcePath,
        PixelSelection requestedSelection,
        int imageWidth,
        int imageHeight,
        IReadOnlyList<EditOperation> existingOperations,
        JpegTranRuntimeStatus? jpegTranRuntime = null)
    {
        if (existingOperations.Any(operation => operation.Enabled))
            return null;

        if (!IsJpegExtension(sourcePath))
            return null;

        var runtime = jpegTranRuntime ?? JpegTranRuntime.Inspect();
        if (!runtime.Available || string.IsNullOrWhiteSpace(runtime.ExecutablePath))
            return null;

        if (!TryReadJpegDimensionsAndOrientation(sourcePath, out _, out _, out var orientation) ||
            !IsDefaultJpegOrientation(orientation))
            return null;

        var plan = LosslessJpegTransformPolicy.PlanCrop(
            requestedSelection,
            imageWidth,
            imageHeight,
            JpegMetadataSegments.ReadMcuSize(sourcePath));

        return plan is { CanApplyLosslessly: true, RequiresTrimConfirmation: true }
            ? plan
            : null;
    }

    internal static LosslessJpegRotationPlan? TryPlanLosslessJpegRotationTrimConfirmation(
        string sourcePath,
        LosslessJpegRotation rotation,
        IReadOnlyList<EditOperation> existingOperations,
        JpegTranRuntimeStatus? jpegTranRuntime = null)
    {
        if (existingOperations.Any(operation => operation.Enabled))
            return null;

        if (!IsJpegExtension(sourcePath))
            return null;

        var runtime = jpegTranRuntime ?? JpegTranRuntime.Inspect();
        if (!runtime.Available || string.IsNullOrWhiteSpace(runtime.ExecutablePath))
            return null;

        if (!TryReadJpegDimensionsAndOrientation(sourcePath, out var imageWidth, out var imageHeight, out var orientation) ||
            !IsDefaultJpegOrientation(orientation))
            return null;

        var plan = LosslessJpegTransformPolicy.PlanRotation(
            imageWidth,
            imageHeight,
            rotation,
            JpegMetadataSegments.ReadMcuSize(sourcePath));

        return plan is { CanApplyLosslessly: true, RequiresTrimConfirmation: true }
            ? plan
            : null;
    }

    private static bool TryReadCropSelection(EditOperation operation, out PixelSelection selection)
    {
        selection = default;
        if (!TryReadInt(operation.Parameters, "x", out var x) ||
            !TryReadInt(operation.Parameters, "y", out var y) ||
            !TryReadInt(operation.Parameters, "width", out var width) ||
            !TryReadInt(operation.Parameters, "height", out var height) ||
            x < 0 ||
            y < 0 ||
            width <= 0 ||
            height <= 0)
        {
            return false;
        }

        selection = new PixelSelection(x, y, width, height);
        return true;
    }

    private static bool TryReadInt(IReadOnlyDictionary<string, string> parameters, string key, out int value)
    {
        value = 0;
        return parameters.TryGetValue(key, out var raw) &&
               int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryReadLosslessRotation(EditOperation operation, out LosslessJpegRotation rotation)
    {
        rotation = default;
        if (!operation.Parameters.TryGetValue("degrees", out var raw) ||
            !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return false;
        }

        var normalized = ((int)Math.Round(parsed) % 360 + 360) % 360;
        rotation = normalized switch
        {
            90 => LosslessJpegRotation.Rotate90,
            180 => LosslessJpegRotation.Rotate180,
            270 => LosslessJpegRotation.Rotate270,
            _ => default
        };
        return normalized is 90 or 180 or 270;
    }

    private static string NormalizeEditKind(string kind)
        => (kind ?? "").Trim().ToLowerInvariant().Replace("_", "-", StringComparison.OrdinalIgnoreCase);

    private static bool IsDefaultJpegOrientation(string orientation)
        => orientation.Equals("Undefined", StringComparison.OrdinalIgnoreCase) ||
           orientation.Equals("TopLeft", StringComparison.OrdinalIgnoreCase);

    private static bool TryReadJpegDimensionsAndOrientation(
        string sourcePath,
        out int width,
        out int height,
        out string orientation)
    {
        width = 0;
        height = 0;
        orientation = "";
        try
        {
            using var image = MagickSafeReader.Ping(sourcePath);
            width = (int)image.Width;
            height = (int)image.Height;
            orientation = image.Orientation.ToString();
            return true;
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsJpegExtension(string sourcePath)
    {
        var extension = Path.GetExtension(sourcePath);
        return extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".jpe", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".jfif", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".jif", StringComparison.OrdinalIgnoreCase);
    }

    private static (string Path, MagickFormat Format) ResolveWritableTarget(string requestedPath)
    {
        if (string.IsNullOrWhiteSpace(requestedPath))
            throw new ArgumentException(Strings.ExportDestinationRequired, nameof(requestedPath));

        var normalizedPath = Path.GetFullPath(requestedPath);
        var ext = Path.GetExtension(normalizedPath).ToLowerInvariant();
        var format = TryResolveFormat(ext);
        return format is not null && CanWrite(format.Value)
            ? (normalizedPath, format.Value)
            : (Path.ChangeExtension(normalizedPath, ".png"), MagickFormat.Png);
    }

    /// <summary>Writes a finished picture with all of its metadata.</summary>
    internal static void WriteAtomically(string targetPath, IMagickImage<float> image)
        => WriteAtomically(targetPath, stream => CodecMetadata.Write([image], stream, image.Write));

    /// <summary>
    /// Writes to a temporary file next to the target, then swaps it in. The codec gets a stream,
    /// never the path: it reads a percent sign in a file or folder name as a page-number pattern.
    /// </summary>
    internal static void WriteAtomically(string targetPath, Action<Stream> write)
    {
        var directory = Path.GetDirectoryName(targetPath);
        if (string.IsNullOrWhiteSpace(directory))
            throw new IOException(Strings.ExportDestinationNoDirectory);
        Directory.CreateDirectory(directory);

        var tempPath = Path.Combine(directory, $".images-export-{Guid.NewGuid():N}{Path.GetExtension(targetPath)}.tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite))
                write(stream);
            MoveIntoPlaceWithRetry(tempPath, targetPath);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    /// <summary>
    /// Completes an atomic export after tolerating brief Windows sharing locks from image readers,
    /// thumbnailers, and security scanners. Permanent access failures still surface after a small,
    /// bounded delay and the caller retains the original destination.
    /// </summary>
    internal static void MoveIntoPlaceWithRetry(
        string tempPath,
        string targetPath,
        int maxAttempts = AtomicMoveAttempts,
        Action<TimeSpan>? retryDelay = null)
    {
        if (maxAttempts <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts));

        retryDelay ??= static delay => Thread.Sleep(delay);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                AtomicFileReplace.Replace(tempPath, targetPath);
                return;
            }
            catch (Exception ex) when (
                attempt < maxAttempts &&
                ex is IOException or UnauthorizedAccessException)
            {
                retryDelay(AtomicMoveRetryDelay);
            }
        }
    }

    private static void PrepareForWrite(MagickImage image, MagickFormat format, uint quality, RegionMap? regions = null)
    {
        EditedMetadata.Refresh(image, regions);
        image.Format = format;
        image.Quality = quality;

        if (RequiresOpaqueBackground(format))
        {
            image.BackgroundColor = MagickColors.White;
            image.Alpha(AlphaAction.Remove);
        }
    }

    private static void ApplyResize(MagickImage image, int maxWidth, int maxHeight)
    {
        if (maxWidth <= 0 && maxHeight <= 0)
            return;

        var width = maxWidth > 0 ? (uint)maxWidth : image.Width;
        var height = maxHeight > 0 ? (uint)maxHeight : image.Height;
        image.Resize(new MagickGeometry(width, height)
        {
            IgnoreAspectRatio = false,
            // "Max dimensions" is a bound, never an upscale target.
            Greater = true
        });
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup; failed temp deletes are harmless and rare.
        }
    }

    internal static MagickImage CreateMagickImage(BitmapSource source)
        => ToMagickImage(source);

    internal static BitmapSource CreateBitmapSource(MagickImage image)
        => ToBitmapSource(image);

    internal static void PrepareForExport(MagickImage image, MagickFormat format, uint quality)
        => PrepareForWrite(image, format, Math.Clamp(quality, 1, 100));

    internal static bool FormatRequiresOpaqueBackground(MagickFormat format)
        => RequiresOpaqueBackground(format);

    internal static bool CanWriteFormat(MagickFormat format)
        => CanWrite(format);

    internal static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{bytes} B"
            : $"{value:0.#} {units[unit]}";
    }

    private static MagickImage ToMagickImage(BitmapSource source)
    {
        var normalized = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        var width = normalized.PixelWidth;
        var height = normalized.PixelHeight;
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException(Strings.ExportNoPixelData);

        var stride = checked(width * 4);
        var pixels = new byte[checked(stride * height)];
        normalized.CopyPixels(pixels, stride, 0);

        var settings = new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.BGRA);
        return new MagickImage(pixels, settings);
    }

    private static BitmapSource ToBitmapSource(MagickImage image)
    {
        var bytes = image.ToByteArray(MagickFormat.Png);
        using var stream = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static MagickFormat? ResolveMagickFormat(string ext) => ext switch
    {
        ".jpg" or ".jpeg" or ".jpe" or ".jfif" => MagickFormat.Jpeg,
        ".jif" => MagickFormat.Jpeg,
        ".png" => MagickFormat.Png,
        ".webp" => MagickFormat.WebP,
        ".avif" => MagickFormat.Avif,
        ".jxl" => MagickFormat.Jxl,
        ".heic" or ".heif" or ".hif" => MagickFormat.Heic,
        ".tif" or ".tiff" => MagickFormat.Tiff,
        ".bmp" => MagickFormat.Bmp,
        ".dib" => MagickFormat.Dib,
        ".gif" => MagickFormat.Gif,
        ".apng" => MagickFormat.APng,
        ".psd" => MagickFormat.Psd,
        ".psb" => MagickFormat.Psb,
        ".pdf" => MagickFormat.Pdf,
        ".pdfa" => MagickFormat.Pdfa,
        ".eps" => MagickFormat.Eps,
        ".svg" => MagickFormat.Svg,
        ".tga" or ".targa" => MagickFormat.Tga,
        ".qoi" => MagickFormat.Qoi,
        ".exr" => MagickFormat.Exr,
        ".hdr" => MagickFormat.Hdr,
        ".jp2" => MagickFormat.Jp2,
        ".j2k" => MagickFormat.J2k,
        ".j2c" => MagickFormat.J2c,
        ".jpc" => MagickFormat.Jpc,
        ".jpm" => MagickFormat.Jpm,
        ".jps" => MagickFormat.Jps,
        ".dds" => MagickFormat.Dds,
        ".ppm" => MagickFormat.Ppm,
        ".pgm" => MagickFormat.Pgm,
        ".pbm" => MagickFormat.Pbm,
        ".pnm" => MagickFormat.Pnm,
        ".pam" => MagickFormat.Pam,
        ".pfm" => MagickFormat.Pfm,
        ".xpm" => MagickFormat.Xpm,
        ".xbm" => MagickFormat.Xbm,
        ".miff" => MagickFormat.Miff,
        ".jng" => MagickFormat.Jng,
        ".wbmp" => MagickFormat.Wbmp,
        ".farbfeld" or ".ff" => MagickFormat.Farbfeld,
        ".dcx" => MagickFormat.Dcx,
        ".pcx" => MagickFormat.Pcx,
        ".pcd" => MagickFormat.Pcd,
        ".pcds" => MagickFormat.Pcds,
        ".pgx" => MagickFormat.Pgx,
        ".six" => MagickFormat.Six,
        ".sixel" => MagickFormat.Sixel,
        ".vicar" => MagickFormat.Vicar,
        ".viff" => MagickFormat.Viff,
        ".vips" => MagickFormat.Vips,
        _ => null
    };

    private static bool RequiresOpaqueBackground(MagickFormat format) => format is
        MagickFormat.Jpeg or
        MagickFormat.Bmp or
        MagickFormat.Ppm or
        MagickFormat.Pgm or
        MagickFormat.Pbm;

    private static bool CanWrite(MagickFormat format)
        => format is not MagickFormat.APng &&
           MagickSecurityPolicy.IsWriteFormatAllowed(format) &&
           MagickFormatInfo.Create(format)?.SupportsWriting == true;
}
