using System.IO;
using ImageMagick;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public sealed record ExportSourceFormatFacts(
    bool HasAlpha,
    bool HasMetadata,
    bool HasColorProfile,
    int AnimationFrameCount,
    int PageCount)
{
    public bool HasAnimation => AnimationFrameCount > 1;
    public bool HasPages => PageCount > 1;
}

public sealed record ExportTargetFormatCapabilities(
    string Extension,
    string FormatLabel,
    bool SupportsAlpha,
    bool SupportsAnimation,
    bool SupportsMultiplePages,
    bool SupportsMetadata,
    bool SupportsColorProfile,
    bool IsLossy);

public static class ExportCapabilityWarningService
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(ExportCapabilityWarningService));

    private static readonly HashSet<string> AnimationExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gif", ".webp", ".apng", ".png", ".avif"
    };

    public static IReadOnlyList<string> BuildWarnings(
        MagickImage image,
        string? sourcePath,
        string extension)
    {
        var normalizedExtension = RenameService.NormalizeExtension(extension);
        var format = ImageExportService.TryResolveFormat(normalizedExtension) ?? MagickFormat.Png;
        return BuildWarnings(image, sourcePath, normalizedExtension, format);
    }

    /// <param name="keepsMetadata">Null when the export path doesn't say; true or false when it is
    /// read from the original file and the person chose to keep or drop EXIF, IPTC and XMP.</param>
    internal static IReadOnlyList<string> BuildWarnings(
        MagickImage image,
        string? sourcePath,
        string extension,
        MagickFormat format,
        bool? keepsMetadata = null,
        ExportSourceFormatFacts? original = null)
    {
        ArgumentNullException.ThrowIfNull(image);

        var target = InspectTarget(extension, format);
        var source = original is null ? InspectSource(image, sourcePath) : Combine(InspectImage(image), original);
        var warnings = new List<string>();

        if (source.HasAlpha && !target.SupportsAlpha)
            warnings.Add("Transparency/alpha will be flattened to white for this target format.");

        if (source.HasAnimation)
            warnings.Add($"Animation has {source.AnimationFrameCount} frames; this export writes the displayed frame only and will not preserve animation.");

        if (source.HasPages)
            warnings.Add($"Source has {source.PageCount} pages/layers; this export writes the selected page or first layer only.");

        if (source.HasMetadata && keepsMetadata != false)
        {
            if (!target.SupportsMetadata)
                warnings.Add("EXIF/IPTC/XMP metadata will likely be dropped because this target format has limited metadata support.");
            else if (keepsMetadata is null)
                warnings.Add("EXIF/IPTC/XMP metadata may not be preserved by this export path.");
        }

        if (source.HasColorProfile)
        {
            warnings.Add(target.SupportsColorProfile
                ? "Embedded ICC color profile should be verified; Images does not yet provide color-managed export proofing."
                : "Embedded ICC color profile will likely be dropped because this target format has limited color-profile support.");
        }

        if (target.IsLossy)
            warnings.Add("Quality changes are lossy; keep the original when comparing compression settings.");

        // No export path writes the second picture an Ultra HDR, Apple or ISO 21496 photo carries.
        if (SourceHasGainMap(sourcePath))
            warnings.Add(Strings.ExportWarningGainMap);

        return warnings;
    }

    internal static bool SourceHasGainMap(string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return false;

        try
        {
            return GainMapInspectionService.Inspect(Path.GetFullPath(sourcePath)).Present;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public static ExportTargetFormatCapabilities InspectTarget(string extension)
    {
        var normalizedExtension = RenameService.NormalizeExtension(extension);
        var format = ImageExportService.TryResolveFormat(normalizedExtension) ?? MagickFormat.Png;
        return InspectTarget(normalizedExtension, format);
    }

    private static ExportTargetFormatCapabilities InspectTarget(string extension, MagickFormat format)
        => new(
            string.IsNullOrWhiteSpace(extension) ? ".png" : extension,
            string.IsNullOrWhiteSpace(extension) ? "PNG" : extension.TrimStart('.').ToUpperInvariant(),
            SupportsAlpha(format),
            SupportsAnimation(format),
            SupportsMultiplePages(format),
            SupportsMetadata(format),
            SupportsColorProfile(format),
            IsLossy(format));

    public static ExportSourceFormatFacts InspectSource(MagickImage image, string? sourcePath)
    {
        ArgumentNullException.ThrowIfNull(image);

        var imageFacts = InspectImage(image);
        if (string.IsNullOrWhiteSpace(sourcePath))
            return imageFacts;

        try
        {
            var normalizedPath = Path.GetFullPath(sourcePath);
            if (!File.Exists(normalizedPath))
                return imageFacts;

            return Combine(imageFacts, InspectSourceFile(normalizedPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Log.LogDebug(ex, "Could not inspect export source path {Path}", sourcePath);
            return imageFacts;
        }
    }

    private static ExportSourceFormatFacts Combine(ExportSourceFormatFacts image, ExportSourceFormatFacts file)
        => new(image.HasAlpha || file.HasAlpha, image.HasMetadata || file.HasMetadata,
            image.HasColorProfile || file.HasColorProfile, Math.Max(image.AnimationFrameCount, file.AnimationFrameCount),
            Math.Max(image.PageCount, file.PageCount));

    // The batch already has the decoder's first frame. Keep its metadata before the edits run.
    internal static ExportSourceFormatFacts InspectSourceFile(string path, MagickImage? decoded = null)
    {
        var frameCount = CountFrames(path, useHost: decoded is not null);
        var firstFrame = decoded is null ? InspectFirstFrame(path) : InspectImage(decoded);
        var (animationFrames, pages) = ClassifySequence(path, frameCount);

        return firstFrame with
        {
            AnimationFrameCount = animationFrames,
            PageCount = pages
        };
    }

    private static ExportSourceFormatFacts InspectFirstFrame(string path)
    {
        try
        {
            CodecRuntime.Configure();

            using var image = MagickSafeReader.Ping(path, CreateSingleFrameReadSettings(path));
            return InspectImage(image);
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            Log.LogDebug(ex, "Could not inspect export source metadata for {Path}", path);
            return new ExportSourceFormatFacts(false, false, false, 1, 1);
        }
    }

    private static ExportSourceFormatFacts InspectImage(MagickImage image)
    {
        var hasMetadata = false;
        var hasColorProfile = false;
        try
        {
            hasMetadata = image.GetExifProfile() is not null ||
                          image.GetIptcProfile() is not null ||
                          image.GetXmpProfile() is not null;
            hasColorProfile = image.GetColorProfile() is not null;
        }
        catch (Exception ex) when (ex is MagickException or NotSupportedException)
        {
            Log.LogDebug(ex, "Could not inspect export source profiles.");
        }

        return new ExportSourceFormatFacts(image.HasAlpha, hasMetadata, hasColorProfile, 1, 1);
    }

    private static int CountFrames(string path, bool useHost)
    {
        try
        {
            if (Path.GetExtension(path) is { } extension &&
                (extension.Equals(".png", StringComparison.OrdinalIgnoreCase) || extension.Equals(".apng", StringComparison.OrdinalIgnoreCase)))
            {
                // ImageMagick counts one frame in an APNG. The animation chunk sits near the start.
                var head = new byte[64 * 1024];
                int read;
                using (var stream = MagickSafeReader.OpenSharedRead(path))
                    read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
                if (ApngReader.IsAnimated(head.AsSpan(0, read)) && ApngReader.Split(File.ReadAllBytes(path)) is { } animation)
                    return animation.Frames.Count;
            }

            if (useHost)
                return ViewDecoder.CountFrames(path);

            CodecRuntime.Configure();

            return MagickSafeReader.CountFrames(
                path,
                SupportedImageFormats.RequiresGhostscript(path) ? CreateCollectionReadSettings(path) : null);
        }
        catch (Exception ex) when (ex is MagickException or DecodeHostException or IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            // InvalidDataException is an IOException: a damaged APNG counts as one frame.
            Log.LogDebug(ex, "Could not count export source frames for {Path}", path);
            return 1;
        }
    }

    private static (int AnimationFrameCount, int PageCount) ClassifySequence(string path, int frameCount)
    {
        if (frameCount <= 1)
            return (1, 1);

        return AnimationExtensions.Contains(Path.GetExtension(path))
            ? (frameCount, 1)
            : (1, frameCount);
    }

    private static MagickReadSettings CreateSingleFrameReadSettings(string path)
    {
        var settings = CreateCollectionReadSettings(path);
        settings.FrameIndex = 0;
        settings.FrameCount = 1;
        return settings;
    }

    private static MagickReadSettings CreateCollectionReadSettings(string path)
    {
        var settings = new MagickReadSettings
        {
            BackgroundColor = MagickColors.White
        };

        if (SupportedImageFormats.RequiresGhostscript(path))
            settings.Density = new Density(72);

        return settings;
    }

    private static bool SupportsAlpha(MagickFormat format)
        => !ImageExportService.FormatRequiresOpaqueBackground(format);

    private static bool SupportsAnimation(MagickFormat format)
        => format is MagickFormat.Gif or MagickFormat.APng or MagickFormat.WebP;

    private static bool SupportsMultiplePages(MagickFormat format)
        => format is MagickFormat.Tiff or MagickFormat.Pdf or MagickFormat.Pdfa or
            MagickFormat.Psd or MagickFormat.Psb or MagickFormat.Dcx or
            MagickFormat.Jpm or MagickFormat.Miff;

    private static bool SupportsMetadata(MagickFormat format)
        => format is MagickFormat.Jpeg or MagickFormat.Png or MagickFormat.Tiff or
            MagickFormat.WebP or MagickFormat.Avif or MagickFormat.Heic or
            MagickFormat.Jxl or MagickFormat.Psd or MagickFormat.Psb or
            MagickFormat.Pdf or MagickFormat.Pdfa or MagickFormat.Jp2 or
            MagickFormat.J2k or MagickFormat.Exr;

    private static bool SupportsColorProfile(MagickFormat format)
        => format is MagickFormat.Jpeg or MagickFormat.Png or MagickFormat.Tiff or
            MagickFormat.WebP or MagickFormat.Avif or MagickFormat.Heic or
            MagickFormat.Jxl or MagickFormat.Psd or MagickFormat.Psb or
            MagickFormat.Pdf or MagickFormat.Pdfa or MagickFormat.Jp2 or
            MagickFormat.J2k or MagickFormat.Exr;

    private static bool IsLossy(MagickFormat format)
        => format is MagickFormat.Jpeg or MagickFormat.WebP or MagickFormat.Avif or MagickFormat.Heic;
}
