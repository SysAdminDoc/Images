using System.IO;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public sealed record ExportPreviewPreset(
    string Name,
    string Extension,
    int Quality,
    int MaxWidth = 0,
    int MaxHeight = 0)
{
    // Built on each read so the preset names follow a language picked in Settings.
    public static IReadOnlyList<ExportPreviewPreset> Defaults =>
    [
        new(Strings.BatchPresetJpegWebCopy, ".jpg", 88, 2400, 2400),
        new(Strings.BatchPresetPngArchiveCopy, ".png", 92, 0, 0),
        new(Strings.BatchPresetWebpBalanced, ".webp", 82, 2400, 2400),
        new(Strings.ExportPreviewAvifCompact, ".avif", 72, 2400, 2400),
        new(Strings.ExportPreviewJpegXlArchive, ".jxl", 90, 0, 0)
    ];

    public override string ToString() => Name;
}

/// <param name="Encoder">Per-format controls for a staged encoder; null keeps Magick.NET.</param>
/// <param name="KeepMetadata">False drops EXIF, IPTC and XMP from an export made from the original file.</param>
/// <param name="MaxBytes">Above 0, the export is kept at or under this many bytes (V140-190).</param>
public sealed record ExportPreviewRequest(
    string Extension,
    int Quality,
    int MaxWidth = 0,
    int MaxHeight = 0,
    ExportEncoderSettings? Encoder = null,
    bool KeepMetadata = true,
    long MaxBytes = 0);

/// <summary>The file an export is read from, with the saved edits to replay on it.</summary>
public sealed record ExportOriginal(string Path, int PageIndex, IReadOnlyList<EditOperation> Operations);

public sealed record ExportPreviewSummary(
    long SourceBytes,
    long EstimatedBytes,
    uint Width,
    uint Height,
    string FormatText,
    string QualityText,
    string SourceSizeText,
    string EstimatedSizeText,
    string DeltaText,
    IReadOnlyList<string> Warnings,
    C2paExportHandoff C2paHandoff)
{
    /// <summary>True when the export was read from the original file rather than the screen picture.</summary>
    public bool FromOriginal { get; init; }

    public string DimensionsText => Width == 0 || Height == 0 ? Strings.BatchDimensionsUnknown : Strings.Format(nameof(Strings.ImageDimensionsFormat), Width, Height);
    public string WarningText => Warnings.Count == 0 ? Strings.ExportPreviewNoWarnings : string.Join(" ", Warnings);
}

public sealed record ExportPreviewResult(
    BitmapSource PreviewImage,
    ExportPreviewSummary Summary)
{
    /// <summary>V50-23: the files to score, when the score tools are staged. The caller disposes it.</summary>
    public PerceptualScorePair? ScorePair { get; init; }
}

public sealed class ExportPreviewService
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(ExportPreviewService));
    private readonly Func<string?, string, C2paExportHandoff> _planC2paExport;
    private readonly Func<ExportEncoderKind, ExportEncoderStatus>? _inspectEncoder;
    private readonly ExportEncoderProcessRunner? _encoderRunner;
    private readonly Func<bool> _scoringAvailable;

    public ExportPreviewService(Func<string?, string, C2paExportHandoff>? planC2paExport = null)
        : this(planC2paExport, inspectEncoder: null, encoderRunner: null)
    {
    }

    internal ExportPreviewService(
        Func<string?, string, C2paExportHandoff>? planC2paExport,
        Func<ExportEncoderKind, ExportEncoderStatus>? inspectEncoder,
        ExportEncoderProcessRunner? encoderRunner,
        Func<bool>? scoringAvailable = null)
    {
        _planC2paExport = planC2paExport ?? C2paManifestService.PlanExportHandoff;
        _inspectEncoder = inspectEncoder;
        _encoderRunner = encoderRunner;
        _scoringAvailable = scoringAvailable ?? (() => PerceptualScoreService.IsAvailable());
    }

    public ExportPreviewResult BuildPreview(
        BitmapSource source,
        string? sourcePath,
        ExportPreviewRequest request,
        CancellationToken cancellationToken = default)
        => BuildPreview(source, sourcePath, request, original: null, cancellationToken);

    /// <param name="original">When given and readable, the preview and size come from this file
    /// with its edits, the same pixels Save copy writes.</param>
    public ExportPreviewResult BuildPreview(
        BitmapSource source,
        string? sourcePath,
        ExportPreviewRequest request,
        ExportOriginal? original,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();
        request = NormalizeRequest(request);

        var originalImage = ImageExportService.TryReadOriginal(original, out _);
        using var image = originalImage ?? ImageExportService.CreateMagickImage(source);
        cancellationToken.ThrowIfCancellationRequested();

        var sourceBytes = TryGetSourceBytes(sourcePath) ?? EstimateDecodedBytes(source.PixelWidth, source.PixelHeight);
        var encoded = Encode(image, request, cancellationToken, score: _scoringAvailable());
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var summary = CreateSummary(image, encoded, sourceBytes, request, sourcePath, originalImage is null ? null : request.KeepMetadata)
                with { FromOriginal = originalImage is not null };
            cancellationToken.ThrowIfCancellationRequested();

            using var preview = new MagickImage(encoded.Bytes);
            var pair = CompleteScorePair(encoded.ScorePair, preview);
            encoded = encoded with { ScorePair = null };
            return new ExportPreviewResult(ImageExportService.CreateBitmapSource(preview), summary) { ScorePair = pair };
        }
        finally
        {
            encoded.ScorePair?.Dispose();
        }
    }

    // A score is extra: when the decoded preview can't be written, the preview still shows.
    private static PerceptualScorePair? CompleteScorePair(PerceptualScorePair? pair, MagickImage preview)
    {
        if (pair is null)
            return null;

        try
        {
            pair.WriteEncoded(preview);
            return pair;
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.LogInformation(ex, "Export preview scores skipped");
            pair.Dispose();
            return null;
        }
    }

    public ExportPreviewSummary EstimateFile(string sourcePath, ExportPreviewRequest request)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            throw new ArgumentException(Strings.ExportPreviewSourcePathRequired, nameof(sourcePath));

        var normalizedPath = Path.GetFullPath(sourcePath);
        if (!File.Exists(normalizedPath))
            throw new IOException(Strings.ExportSourceMissing);

        request = NormalizeRequest(request);
        using var image = MagickSafeReader.Read(normalizedPath);
        var sourceBytes = TryGetSourceBytes(normalizedPath) ?? 0;
        var encoded = Encode(image, request, CancellationToken.None, score: false);
        return CreateSummary(image, encoded, sourceBytes, request, normalizedPath, keepsMetadata: null);
    }

    public BitmapSource BuildDifference(BitmapSource source, BitmapSource encodedPreview)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(encodedPreview);

        using var sourceImage = ImageExportService.CreateMagickImage(source);
        using var encodedImage = ImageExportService.CreateMagickImage(encodedPreview);
        using var sourceComparable = (MagickImage)sourceImage.Clone();
        using var difference = (MagickImage)encodedImage.Clone();

        if (sourceComparable.Width != difference.Width || sourceComparable.Height != difference.Height)
        {
            sourceComparable.Resize(new MagickGeometry(difference.Width, difference.Height)
            {
                IgnoreAspectRatio = false
            });
        }

        difference.Composite(sourceComparable, CompositeOperator.Difference);
        difference.AutoLevel();
        return ImageExportService.CreateBitmapSource(difference);
    }

    public static ExportPreviewRequest NormalizeRequest(ExportPreviewRequest request)
    {
        var extension = RenameService.NormalizeExtension(request.Extension);
        var format = string.IsNullOrWhiteSpace(extension)
            ? null
            : ImageExportService.TryResolveFormat(extension);
        if (format is null || !ImageExportService.CanWriteFormat(format.Value))
            extension = ".png";

        return request with
        {
            Extension = extension,
            Quality = Math.Clamp(request.Quality, 1, 100),
            MaxWidth = Math.Max(0, request.MaxWidth),
            MaxHeight = Math.Max(0, request.MaxHeight),
            Encoder = request.Encoder?.Normalize(),
            MaxBytes = Math.Max(0, request.MaxBytes)
        };
    }

    public static ExportPreviewRequest FromPreset(ExportPreviewPreset preset)
        => NormalizeRequest(new ExportPreviewRequest(preset.Extension, preset.Quality, preset.MaxWidth, preset.MaxHeight));

    private ExportPreviewSummary CreateSummary(
        MagickImage image,
        EncodedPreview encoded,
        long sourceBytes,
        ExportPreviewRequest request,
        string? sourcePath,
        bool? keepsMetadata)
    {
        var format = ImageExportService.TryResolveFormat(request.Extension) ?? MagickFormat.Png;
        var delta = encoded.Bytes.LongLength - sourceBytes;
        return new ExportPreviewSummary(
            sourceBytes,
            encoded.Bytes.LongLength,
            encoded.Width,
            encoded.Height,
            request.Extension.TrimStart('.').ToUpperInvariant(),
            encoded.Quality.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ImageExportService.FormatBytes(sourceBytes),
            ImageExportService.FormatBytes(encoded.Bytes.LongLength),
            FormatDelta(delta),
            ExportCapabilityWarningService.BuildWarnings(image, sourcePath, request.Extension, format, keepsMetadata),
            _planC2paExport(sourcePath, request.Extension));
    }

    private EncodedPreview Encode(MagickImage image, ExportPreviewRequest request, CancellationToken cancellationToken, bool score)
    {
        var format = ImageExportService.TryResolveFormat(request.Extension) ?? MagickFormat.Png;
        cancellationToken.ThrowIfCancellationRequested();

        using var copy = image.Clone();
        cancellationToken.ThrowIfCancellationRequested();

        ApplyResize(copy, request);
        cancellationToken.ThrowIfCancellationRequested();

        PrepareForPreview(copy, format, (uint)request.Quality);
        if (!request.KeepMetadata)
            ImageExportService.StripPhotoMetadata(copy);
        var scorePair = score ? StartScorePair(copy) : null;
        // The preview and the size estimate come from the encoder that Save copy will run.
        var encoder = ImageExportService.ChooseEncoder(request.Extension, request.Encoder, _inspectEncoder);
        byte[] bytes;
        var quality = (uint)request.Quality;
        var width = copy.Width;
        var height = copy.Height;
        try
        {
            if (request.MaxBytes > 0)
            {
                var fit = ExportSizeLimit.FitOrThrow(
                    copy,
                    quality,
                    request.MaxBytes,
                    ImageExportService.SizeLimitEncoder(encoder, request.Encoder, _encoderRunner),
                    cancellationToken);
                (bytes, quality, width, height) = (fit.Bytes, fit.Quality, fit.Width, fit.Height);
                if (scorePair is not null && (width != copy.Width || height != copy.Height))
                {
                    // The scores compare same-size pictures; a shrunk fit has nothing to line up with.
                    scorePair.Dispose();
                    scorePair = null;
                }
            }
            else
            {
                bytes = encoder is null
                    ? copy.ToByteArray(format)
                    : ExportEncoderService.Encode(copy, encoder, request.Encoder!, request.Quality, _encoderRunner);
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch
        {
            scorePair?.Dispose();
            throw;
        }

        return new EncodedPreview(bytes, width, height, quality) { ScorePair = scorePair };
    }

    // The reference is the picture the encoder is given: resized, flattened and stripped the same way.
    private static PerceptualScorePair? StartScorePair(IMagickImage<float> reference)
    {
        PerceptualScorePair? pair = null;
        try
        {
            pair = PerceptualScoreService.StartPair(reference.Width, reference.Height);
            pair.WriteReference(reference);
            return pair;
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException)
        {
            Log.LogInformation(ex, "Export preview scores skipped");
            pair?.Dispose();
            return null;
        }
    }

    private static void ApplyResize(IMagickImage<float> image, ExportPreviewRequest request)
    {
        if (request.MaxWidth <= 0 && request.MaxHeight <= 0)
            return;

        var width = request.MaxWidth > 0 ? (uint)request.MaxWidth : image.Width;
        var height = request.MaxHeight > 0 ? (uint)request.MaxHeight : image.Height;
        image.Resize(new MagickGeometry(width, height)
        {
            IgnoreAspectRatio = false,
            // "Max dimensions" is a bound, never an upscale target.
            Greater = true
        });
    }

    private static void PrepareForPreview(IMagickImage<float> image, MagickFormat format, uint quality)
    {
        image.Format = format;
        image.Quality = Math.Clamp(quality, 1, 100);

        if (ImageExportService.FormatRequiresOpaqueBackground(format))
        {
            image.BackgroundColor = MagickColors.White;
            image.Alpha(AlphaAction.Remove);
        }
    }

    private static long? TryGetSourceBytes(string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return null;

        try
        {
            var info = new FileInfo(sourcePath);
            return info.Exists ? info.Length : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static long EstimateDecodedBytes(int width, int height)
        => width <= 0 || height <= 0 ? 0 : checked((long)width * height * 4);

    private static string FormatDelta(long bytes)
    {
        if (bytes == 0)
            return Strings.BatchSameSize;

        var sign = bytes > 0 ? "+" : "-";
        return sign + ImageExportService.FormatBytes(Math.Abs(bytes));
    }

    private sealed record EncodedPreview(byte[] Bytes, uint Width, uint Height, uint Quality)
    {
        public PerceptualScorePair? ScorePair { get; init; }
    }
}
