using System.Collections.Concurrent;
using System.Globalization;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

/// <summary>One best-of try: a format at a quality, the bytes it took and the score it got.</summary>
public sealed record BestOfCandidate(string Format, string Extension, uint Quality, long Bytes, double? Score, bool MeetsTarget)
{
    public string Display => Strings.Format(
        nameof(Strings.ExportPreviewBestOfRowFormat),
        Format,
        Quality,
        ExportSizeLimit.Describe(Bytes),
        Score is { } score ? score.ToString("0.0", CultureInfo.CurrentCulture) : Strings.ExportPreviewBestOfNoScore,
        MeetsTarget ? Strings.ExportPreviewBestOfPasses : Strings.ExportPreviewBestOfFalls);
}

/// <summary>The smallest try that met the target (null when none did) and every try that was made.</summary>
public sealed record BestOfResult(BestOfCandidate? Winner, IReadOnlyList<BestOfCandidate> Tried);

/// <summary>A format best-of tries, with the qualities it may use, lowest first.</summary>
internal sealed record BestOfFamily(string Name, string Extension, MagickFormat Format, uint[] Qualities);

/// <summary>Scores an encoded try against the picture it came from. Null when it can't be scored.</summary>
internal delegate double? BestOfScorer(MagickImage reference, byte[] encoded, string extension, uint quality, CancellationToken cancellationToken);

/// <summary>
/// V50-22: best-of export. Each format is tried at stepped qualities and scored with SSIMULACRA2;
/// the smallest file that still scores at or above the target wins. A format's qualities are
/// searched by halving, since a lower quality never scores higher, so each format takes about
/// three tries. Formats run side by side, capped at the CPU count minus one and by memory, and
/// use the staged encoder for their extension when there is one (lossless off), else Magick.
/// </summary>
internal static class BestOfExport
{
    public const double DefaultTarget = 80;
    private const long MemoryBudgetBytes = 1_500_000_000;

    internal static readonly BestOfFamily[] Families =
    [
        new("JPEG", ".jpg", MagickFormat.Jpeg, [60, 70, 75, 80, 85, 90, 95]),
        new("WebP", ".webp", MagickFormat.WebP, [60, 70, 80, 90, 95]),
        new("AVIF", ".avif", MagickFormat.Avif, [50, 60, 70, 80, 90]),
        new("JPEG XL", ".jxl", MagickFormat.Jxl, [60, 70, 80, 90, 95])
    ];

    /// <summary>Best-of needs SSIMULACRA2; without it the export stays a normal export.</summary>
    public static bool IsAvailable(string? baseDirectory = null)
        => ExportEncoderRuntime.FindPinnedMetric(PerceptualScoreService.Ssimulacra2Name, baseDirectory) is not null;

    public static BestOfResult Run(
        MagickImage prepared,
        RegionMap? regions,
        bool keepMetadata,
        double target,
        ExportEncoderSettings? encoderSettings,
        CancellationToken cancellationToken,
        IProgress<BestOfCandidate>? progress = null,
        Func<ExportEncoderKind, ExportEncoderStatus>? inspectEncoder = null,
        ExportEncoderProcessRunner? encoderRunner = null,
        BestOfScorer? score = null)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        cancellationToken.ThrowIfCancellationRequested();
        score ??= ScoreWithSsimulacra2;
        var settings = (encoderSettings ?? ExportEncoderSettings.Default) with
        {
            WebPLossless = false,
            AvifLossless = false,
            JxlLossless = false
        };

        // Every try holds a full-size copy in float pixels while it encodes.
        var perTry = Math.Max(1L, (long)prepared.Width * prepared.Height * 16 * 2);
        var parallel = (int)Math.Clamp(Math.Min(Environment.ProcessorCount - 1, MemoryBudgetBytes / perTry), 1, Families.Length);
        var gate = new object();
        var tried = new ConcurrentBag<BestOfCandidate>();

        Parallel.ForEach(
            Families,
            new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = cancellationToken },
            family =>
            {
                var encode = ImageExportService.SizeLimitEncoder(
                    ImageExportService.ChooseEncoder(family.Extension, settings, inspectEncoder),
                    settings,
                    encoderRunner);
                var low = 0;
                var high = family.Qualities.Length - 1;
                while (low <= high)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var middle = low + (high - low) / 2;
                    var quality = family.Qualities[middle];
                    byte[] bytes;
                    MagickImage candidate;
                    lock (gate)
                        candidate = (MagickImage)prepared.Clone();
                    using (candidate)
                    {
                        ImageExportService.PrepareCandidate(candidate, family.Format, quality, regions, keepMetadata);
                        bytes = encode(candidate, quality);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    MagickImage reference;
                    lock (gate)
                        reference = (MagickImage)prepared.Clone();
                    double? result;
                    using (reference)
                        result = score(reference, bytes, family.Extension, quality, cancellationToken);

                    var tryResult = new BestOfCandidate(family.Name, family.Extension, quality, bytes.LongLength, result, result >= target);
                    tried.Add(tryResult);
                    progress?.Report(tryResult);
                    if (tryResult.MeetsTarget)
                        high = middle - 1;
                    else
                        low = middle + 1;
                }
            });

        var ordered = tried
            .OrderBy(candidate => Array.FindIndex(Families, family => family.Name == candidate.Format))
            .ThenBy(candidate => candidate.Quality)
            .ToArray();
        return new BestOfResult(ordered.Where(candidate => candidate.MeetsTarget).MinBy(candidate => candidate.Bytes), ordered);
    }

    private static double? ScoreWithSsimulacra2(MagickImage reference, byte[] encoded, string extension, uint quality, CancellationToken cancellationToken)
    {
        using var decoded = MagickSafeReader.Read(encoded, extension);
        using var pair = PerceptualScoreService.StartPair(reference.Width, reference.Height);
        pair.WriteReference(reference);
        pair.WriteEncoded(decoded);
        return PerceptualScoreService.ScoreSsimulacra2(pair, cancellationToken);
    }
}
